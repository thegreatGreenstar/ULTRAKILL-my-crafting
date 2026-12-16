// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace UKMC.Link
{
    /// <summary>
    /// The ULTRAKILL half of the version 1 link: discover the rendezvous file
    /// in the shared /dev/shm directory, connect to the Horizon mod's loopback
    /// control port, complete the version handshake and then exchange input and
    /// state. Runs on its own background thread, the same shape as
    /// UKPassthrough's link thread.
    /// </summary>
    internal sealed class LinkClient
    {
        private const ushort ProtocolMin = 1;
        private const ushort ProtocolMax = 1;
        private const string PluginVersion = "ukmc_link 0.1.0";
        private const float StateInterval = 0.1f;

        private readonly InputFeeder feeder;
        private readonly object writeGate = new object();
        private readonly Stopwatch clock = Stopwatch.StartNew();

        private Thread thread;
        private volatile bool running;
        private volatile int worldId;
        private volatile bool closed;
        private TcpClient client;
        private RecordStream records;
        private Timer heartbeat;
        private uint pingId;
        private ulong stateSeq;
        private float nextState;
        private float nextAliveLog;
        private float nextNullLog;
        private long lastSeenMs;
        private int timeoutMs = 5000;
        private int inputsLogged;

        public LinkClient(InputFeeder feeder)
        {
            this.feeder = feeder;
        }

        public void Start()
        {
            running = true;
            thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "UKMC link",
            };
            thread.Start();
        }

        public void Stop()
        {
            running = false;
            Abort();
            thread?.Join(1000);
        }

        /// <summary>Called once per frame on the Unity main thread.</summary>
        public void Tick()
        {
            int id = worldId;
            if (id == 0)
            {
                return;
            }
            float now = Time.realtimeSinceStartup;
            if (now >= nextAliveLog)
            {
                nextAliveLog = now + 5f;
                LinkPlugin.Proof("tick alive world=" + id + " " + GameState.Why());
            }
            if (now < nextState)
            {
                return;
            }
            nextState = now + StateInterval;
            JObject state;
            try
            {
                state = GameState.Read(id, ++stateSeq);
            }
            catch (Exception error)
            {
                LinkPlugin.Proof("state read failed: " + error);
                return;
            }
            if (state == null)
            {
                if (now >= nextNullLog)
                {
                    nextNullLog = now + 1f;
                    LinkPlugin.Proof("state null " + GameState.Why());
                }
                return;
            }
            Send(state);
            if (stateSeq <= 3)
            {
                LinkPlugin.Proof("state seq=" + stateSeq + " pos=" + state["pos"].ToString(Newtonsoft.Json.Formatting.None));
            }
        }

        private void Run()
        {
            while (running)
            {
                try
                {
                    ServeOnce();
                }
                catch (Exception error)
                {
                    LinkPlugin.Proof("link ended: " + error.Message);
                    if (running)
                    {
                        LinkPlugin.Log.LogWarning("link ended: " + error.Message + ", retrying");
                    }
                }
                finally
                {
                    Teardown();
                }
                Thread.Sleep(1000);
            }
        }

        private void ServeOnce()
        {
            string dir = FindRuntimeDir();
            JObject rendezvous = ReadRendezvous(dir);
            string session = (string)rendezvous["session"];
            string token = (string)rendezvous["token"];
            int port = (int)rendezvous["port"];
            LinkPlugin.Log.LogInfo("rendezvous " + dir + " port=" + port + " session=" + session);
            LinkPlugin.Proof("rendezvous port=" + port + " session=" + session);

            using (client = new TcpClient())
            {
                client.Connect(IPAddress.Loopback, port);
                client.NoDelay = true;
                using (NetworkStream stream = client.GetStream())
                {
                    lock (writeGate)
                    {
                        records = new RecordStream(stream, 0);
                    }
                    clock.Restart();
                    Send(new JObject
                    {
                        ["t"] = "hello",
                        ["token"] = token,
                        ["side"] = "ultrakill",
                        ["protocol_min"] = ProtocolMin,
                        ["protocol_max"] = ProtocolMax,
                        ["transport"] = "tcp",
                        ["plugin"] = PluginVersion,
                        ["game"] = GameVersion(),
                        ["pid"] = (uint)Process.GetCurrentProcess().Id,
                    });

                    JObject welcome = records.ReadJson();
                    lastSeenMs = clock.ElapsedMilliseconds;
                    if ((string)welcome["t"] != "welcome" || (string)welcome["side"] != "horizon")
                    {
                        throw new InvalidDataException("expected welcome, got " + welcome);
                    }
                    if ((string)welcome["session"] != session)
                    {
                        Send(Messages.Error("handshake_failed", "session changed"));
                        throw new InvalidDataException("welcome session differs from the rendezvous file");
                    }
                    int protocol = (int)welcome["protocol"];
                    if (protocol < ProtocolMin || protocol > ProtocolMax)
                    {
                        Send(Messages.Error("unsupported_version", "no common version", ProtocolMin, ProtocolMax));
                        throw new InvalidDataException("welcome protocol " + protocol + " is outside our range");
                    }
                    string transport = (string)welcome["transport"];
                    if (transport != "tcp" || !(welcome["frame"] is JObject))
                    {
                        Send(Messages.Error("transport_unavailable", "this proof speaks tcp"));
                        throw new InvalidDataException("unsupported welcome transport or frame");
                    }
                    int heartbeatMs = (int)welcome["heartbeat_ms"];
                    timeoutMs = (int)welcome["timeout_ms"];
                    LinkPlugin.Log.LogInfo("welcome protocol=" + protocol + " transport=" + transport
                        + " frame=" + welcome["frame"].ToString(Newtonsoft.Json.Formatting.None)
                        + " heartbeat_ms=" + heartbeatMs + " timeout_ms=" + timeoutMs);

                    Send(new JObject
                    {
                        ["t"] = "ready",
                        ["session"] = session,
                        ["transport"] = "tcp",
                    });
                    JObject ack = records.ReadJson();
                    lastSeenMs = clock.ElapsedMilliseconds;
                    if ((string)ack["t"] != "ready_ack" || (string)ack["session"] != session)
                    {
                        throw new InvalidDataException("bad ready_ack: " + ack);
                    }

                    LinkPlugin.Log.LogInfo("handshake complete session=" + session);
                    LinkPlugin.Proof("handshake complete session=" + session);
                    worldId = 0;
                    stateSeq = 0;
                    nextState = 0f;
                    inputsLogged = 0;
                    closed = false;
                    heartbeat = new Timer(Heartbeat, null, heartbeatMs, heartbeatMs);
                    ReadLoop();
                }
            }
        }

        private void ReadLoop()
        {
            LinkPlugin.Proof("read loop waiting");
            while (running && !closed)
            {
                JObject message = records.ReadJson();
                lastSeenMs = clock.ElapsedMilliseconds;
                Handle(message);
            }
            LinkPlugin.Proof("read loop ended");
        }

        private void Handle(JObject message)
        {
            string type = (string)message["t"];
            switch (type)
            {
                case "ping":
                    Send(new JObject { ["t"] = "pong", ["id"] = message["id"], ["ts"] = message["ts"] });
                    break;
                case "pong":
                    break;
                case "input":
                    feeder.Apply(message);
                    LinkPlugin.Proof("input seq=" + message["seq"] + " move=" + message["move"]
                        + " actions=" + message["actions"]);
                    if (inputsLogged < 20)
                    {
                        inputsLogged++;
                        LinkPlugin.Log.LogInfo("input seq=" + message["seq"] + " move=" + message["move"]
                            + " actions=" + message["actions"]);
                    }
                    break;
                case "input_reset":
                    feeder.ReleaseAll();
                    LinkPlugin.Log.LogInfo("input reset: " + message["reason"]);
                    break;
                case "focus":
                    if (!(bool)message["focused"] || !(bool)message["playing"])
                    {
                        feeder.ReleaseAll();
                    }
                    LinkPlugin.Log.LogInfo("focus focused=" + message["focused"] + " playing=" + message["playing"]);
                    LinkPlugin.Proof("focus focused=" + message["focused"] + " playing=" + message["playing"]);
                    break;
                case "pointer":
                    break;
                case "world":
                    worldId = (int)message["id"];
                    stateSeq = 0;
                    LinkPlugin.Log.LogInfo("world id=" + worldId + " dimension=" + message["dimension"]);
                    LinkPlugin.Proof("world id=" + worldId + " dimension=" + message["dimension"]);
                    break;
                case "world_close":
                    if ((int)message["id"] == worldId)
                    {
                        worldId = 0;
                    }
                    break;
                case "switch":
                    Send(new JObject
                    {
                        ["t"] = "switch_ack",
                        ["seq"] = message["seq"],
                        ["v1"] = true,
                        ["ok"] = true,
                    });
                    LinkPlugin.Log.LogInfo("switch to v1 acknowledged");
                    break;
                case "player":
                case "section":
                case "section_unload":
                case "block_def":
                    break;
                case "bye":
                    LinkPlugin.Log.LogInfo("peer said bye: " + message["reason"]);
                    closed = true;
                    break;
                case "error":
                    LinkPlugin.Log.LogWarning("peer error " + message["code"] + ": " + message["message"]);
                    closed = true;
                    break;
                default:
                    LinkPlugin.Log.LogInfo("ignored message t=" + type);
                    break;
            }
        }

        private void Heartbeat(object _)
        {
            try
            {
                if (!running || records == null)
                {
                    return;
                }
                pingId++;
                LinkPlugin.Proof("heartbeat ping " + pingId);
                Send(new JObject
                {
                    ["t"] = "ping",
                    ["id"] = pingId,
                    ["ts"] = (ulong)clock.ElapsedMilliseconds,
                });
                if (clock.ElapsedMilliseconds - Interlocked.Read(ref lastSeenMs) > timeoutMs)
                {
                    LinkPlugin.Proof("heartbeat timeout, closing");
                    LinkPlugin.Log.LogWarning("link silent for " + timeoutMs + " ms, closing");
                    Abort();
                }
            }
            catch (Exception error)
            {
                LinkPlugin.Log.LogError("heartbeat failed: " + error);
                Abort();
            }
        }

        private void Send(JObject message)
        {
            lock (writeGate)
            {
                if (records == null)
                {
                    return;
                }
                try
                {
                    records.WriteJson(message);
                }
                catch (Exception error)
                {
                    LinkPlugin.Log.LogWarning("send failed: " + error.Message);
                    Abort();
                }
            }
        }

        private void Abort()
        {
            try
            {
                client?.Close();
            }
            catch
            {
                // closing is best effort
            }
        }

        private void Teardown()
        {
            LinkPlugin.Proof("teardown");
            heartbeat?.Dispose();
            heartbeat = null;
            feeder.ReleaseAll();
            worldId = 0;
            lock (writeGate)
            {
                records = null;
            }
            client = null;
        }

        private static string FindRuntimeDir()
        {
            string root = Directory.Exists(@"Z:\dev\shm") ? @"Z:\dev\shm" : "/dev/shm";
            if (!Directory.Exists(root))
            {
                throw new DirectoryNotFoundException("no shared memory directory at " + root);
            }
            string[] dirs = Directory.GetDirectories(root)
                .Where(path =>
                {
                    string name = Path.GetFileName(path);
                    return name.StartsWith("ukmc-") && name.Length > 5 && name.Skip(5).All(char.IsDigit);
                })
                .ToArray();
            if (dirs.Length != 1)
            {
                throw new InvalidOperationException("expected exactly one ukmc-<uid> directory, found " + dirs.Length);
            }
            return dirs[0];
        }

        private static JObject ReadRendezvous(string dir)
        {
            JObject rendezvous = JObject.Parse(File.ReadAllText(Path.Combine(dir, "rendezvous.json")));
            if ((string)rendezvous["magic"] != "UKMC" || (int)rendezvous["version"] != 1)
            {
                throw new InvalidDataException("bad rendezvous file");
            }
            return rendezvous;
        }

        private static string GameVersion()
        {
            string version = Application.version;
            return string.IsNullOrEmpty(version) ? "ULTRAKILL unknown" : "ULTRAKILL " + version;
        }
    }
}
