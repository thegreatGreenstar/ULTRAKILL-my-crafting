// SPDX-License-Identifier: MIT
// Plain assertions for the plugin core, which needs no game and no BepInEx.

using System;
using UKMC.Plugin;

internal static class Program
{
    private static int failures;

    private static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--emit")
        {
            FrameTests.Emit(args[1]);
            return 0;
        }

        if (args.Length == 3 && args[0] == "--sections")
        {
            return SectionRun.Run(args[1], args[2]);
        }

        if (args.Length >= 2 && args[0] == "--fake-horizon")
        {
            string transport = "shm";
            int frames = 5;
            for (int index = 2; index + 1 < args.Length; index += 2)
            {
                if (args[index] == "--transport")
                {
                    transport = args[index + 1];
                }
                else if (args[index] == "--frames")
                {
                    frames = int.Parse(args[index + 1], System.Globalization.CultureInfo.InvariantCulture);
                }
                else
                {
                    throw new System.ArgumentException("unknown option " + args[index]);
                }
            }

            return FakeHorizonRun.Run(args[1], transport, frames);
        }

        if (args.Length >= 2 && args[0] == "--link-horizon")
        {
            string transport = "shm";
            int frames = 5;
            for (int index = 2; index + 1 < args.Length; index += 2)
            {
                if (args[index] == "--transport")
                {
                    transport = args[index + 1];
                }
                else if (args[index] == "--frames")
                {
                    frames = int.Parse(args[index + 1], System.Globalization.CultureInfo.InvariantCulture);
                }
                else
                {
                    throw new System.ArgumentException("unknown option " + args[index]);
                }
            }

            return LinkHorizonRun.Run(args[1], transport, frames);
        }

        Run("identity is stable", IdentityIsStable);
        Run("transport names round-trip", TransportNamesRoundTrip);
        Run("defaults validate", DefaultsValidate);
        Run("timeout bounds", TimeoutBounds);
        Run("rendezvous directory bounds", RendezvousDirectoryBounds);
        Run("startup report describes the link", StartupReportDescribesLink);
        Run("startup report never carries a token", StartupReportHasNoSecret);
        Run("startup report rejects bad options", StartupReportRejectsBadOptions);
        ArenaColliderTests.Register(Run);
        BlockMesherTests.Register(Run);
        BlockWorldTests.Register(Run);
        ClipTrackerTests.Register(Run);
        FrameTests.Register(Run);
        FocusTests.Register(Run);
        MoveWatchTests.Register(Run);
        ViewmodelLightTests.Register(Run);
        LinkTests.Register(Run);

        Console.WriteLine(failures == 0
            ? "all plugin core tests pass"
            : failures + " plugin core test(s) failed");
        return failures == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            Console.WriteLine("ok   " + name);
        }
        catch (Exception error)
        {
            failures++;
            Console.WriteLine("FAIL " + name + ": " + error.Message);
        }
    }

    private static void IdentityIsStable()
    {
        Equal("dev.ukmc.ultrakill", PluginIdentity.Id, "id");
        Equal(PluginIdentity.Id.ToLowerInvariant(), PluginIdentity.Id, "id is lowercase");
        Equal("1..2", PluginIdentity.ProtocolRange, "protocol range");
        string[] parts = PluginIdentity.Version.Split('.');
        Equal(3, parts.Length, "version has three parts");
        foreach (string part in parts)
        {
            int value;
            True(int.TryParse(part, out value) && value >= 0, "version part is a number");
        }
    }

    private static void TransportNamesRoundTrip()
    {
        Equal(FrameTransportPreference.Auto, PluginOptions.ParseTransport("auto"), "auto");
        Equal(FrameTransportPreference.Auto, PluginOptions.ParseTransport(null), "null means auto");
        Equal(FrameTransportPreference.SharedMemory, PluginOptions.ParseTransport("SHM"), "shm is case-insensitive");
        Equal(FrameTransportPreference.Tcp, PluginOptions.ParseTransport(" tcp "), "tcp is trimmed");
        Throws<ArgumentException>(() => PluginOptions.ParseTransport("udp"), "unknown transport");
        foreach (FrameTransportPreference value in Enum.GetValues(typeof(FrameTransportPreference)))
        {
            Equal(value, PluginOptions.ParseTransport(PluginOptions.TransportName(value)), "round trip " + value);
        }
    }

    private static void DefaultsValidate()
    {
        var options = new PluginOptions();
        options.Validate();
        Equal(FrameTransportPreference.Auto, options.Transport, "default transport");
        Equal(PluginOptions.DefaultHandshakeTimeoutMs, options.HandshakeTimeoutMs, "default timeout");
    }

    private static void TimeoutBounds()
    {
        new PluginOptions { HandshakeTimeoutMs = PluginOptions.MinTimeoutMs }.Validate();
        new PluginOptions { HandshakeTimeoutMs = PluginOptions.MaxTimeoutMs }.Validate();
        new PluginOptions { ReconnectDelayMs = PluginOptions.MinTimeoutMs }.Validate();
        new PluginOptions { ReconnectDelayMs = PluginOptions.MaxTimeoutMs }.Validate();
        Throws<ArgumentException>(
            () => new PluginOptions { HandshakeTimeoutMs = PluginOptions.MinTimeoutMs - 1 }.Validate(),
            "handshake timeout below the minimum");
        Throws<ArgumentException>(
            () => new PluginOptions { HandshakeTimeoutMs = PluginOptions.MaxTimeoutMs + 1 }.Validate(),
            "handshake timeout above the maximum");
        Throws<ArgumentException>(
            () => new PluginOptions { ReconnectDelayMs = PluginOptions.MinTimeoutMs - 1 }.Validate(),
            "reconnect delay below the minimum");
    }

    private static void RendezvousDirectoryBounds()
    {
        new PluginOptions { RendezvousDirectory = "/dev/shm/ukmc-1000" }.Validate();
        new PluginOptions { RendezvousDirectory = new string('a', PluginOptions.MaxRendezvousDirectoryLength) }.Validate();
        Throws<ArgumentException>(
            () => new PluginOptions { RendezvousDirectory = new string('a', PluginOptions.MaxRendezvousDirectoryLength + 1) }.Validate(),
            "directory too long");
        Throws<ArgumentException>(
            () => new PluginOptions { RendezvousDirectory = "/dev/shm/ukmc\0-1000" }.Validate(),
            "directory with NUL");
    }

    private static void StartupReportDescribesLink()
    {
        var options = new PluginOptions
        {
            Transport = FrameTransportPreference.Tcp,
            HandshakeTimeoutMs = 5000,
        };
        string line = StartupReport.Format(options);
        Contains(line, PluginIdentity.Name, "name");
        Contains(line, PluginIdentity.Version, "version");
        Contains(line, "protocol 1..2", "protocol range");
        Contains(line, "transport tcp", "transport");
        Contains(line, "Horizon rendezvous", "control source");
        Contains(line, "5000 ms", "timeout");
        True(line.IndexOf("127.0.0.1", StringComparison.Ordinal) < 0, "no guessed address");
    }

    private static void StartupReportHasNoSecret()
    {
        string line = StartupReport.Format(new PluginOptions());
        True(line.IndexOf("token", StringComparison.OrdinalIgnoreCase) < 0, "no token word");
        True(line.IndexOf("session", StringComparison.OrdinalIgnoreCase) < 0, "no session word");
        True(line.IndexOf("deadbeef", StringComparison.OrdinalIgnoreCase) < 0, "no hex secret");
    }

    private static void StartupReportRejectsBadOptions()
    {
        Throws<ArgumentNullException>(() => StartupReport.Format(null), "null options");
        Throws<ArgumentException>(
            () => StartupReport.Format(new PluginOptions { HandshakeTimeoutMs = 1 }),
            "invalid options");
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual))
        {
            throw new Exception(what + ": expected " + expected + ", got " + actual);
        }
    }

    private static void True(bool value, string what)
    {
        if (!value)
        {
            throw new Exception(what);
        }
    }

    private static void Contains(string text, string part, string what)
    {
        if (text.IndexOf(part, StringComparison.Ordinal) < 0)
        {
            throw new Exception(what + ": \"" + part + "\" missing from \"" + text + "\"");
        }
    }

    private static void Throws<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception error)
        {
            throw new Exception(what + ": expected " + typeof(T).Name + ", got " + error.GetType().Name);
        }

        throw new Exception(what + ": expected " + typeof(T).Name + ", nothing was thrown");
    }
}
