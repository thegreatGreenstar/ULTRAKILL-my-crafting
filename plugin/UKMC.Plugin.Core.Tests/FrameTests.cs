// SPDX-License-Identifier: MIT
// Frame sender tests: slot bytes against the shared fixtures, the exchange
// mailbox under real concurrency, the TCP fallback and the no-Win32 guard.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using UKMC.Plugin;
using UKMC.Protocol;

internal static class FrameTests
{
    private const string Session = "0123456789abcdef0123456789abcdef";

    public static void Register(System.Action<string, System.Action> run)
    {
        run("frame slot matches the shared fixture", SlotMatchesFixture);
        run("three planes match the shared fixture", ThreePlanesMatchFixture);
        run("bottom-left origin matches the shared fixture", BottomLeftMatchesFixture);
        run("geometry matches the protocol formulas", GeometryMatchesProtocol);
        run("frame ids increase", FrameIdsIncrease);
        run("frame ids may have gaps", FrameIdsMayHaveGaps);
        run("rejects bad plane input", RejectsBadPlaneInput);
        run("rejects bad limits", RejectsBadLimits);
        run("segment publishes whole frames", SegmentPublishesFrames);
        run("segment keeps the newest frame", SegmentKeepsNewestFrame);
        run("segment rejects a mismatched identity", SegmentRejectsMismatchedIdentity);
        run("segment exchanges under contention", SegmentExchangesUnderContention);
        run("tcp queue coalesces to the newest", TcpQueueCoalesces);
        run("tcp record carries a frame header", TcpRecordCarriesFrameHeader);
        run("frame path has no Win32 import", FramePathHasNoWin32);
    }

    /// <summary>Write a scripted sender run for the Python contract check.</summary>
    public static void Emit(string directory)
    {
        Directory.CreateDirectory(directory);
        string slotsDirectory = Path.Combine(directory, "slots");
        Directory.CreateDirectory(slotsDirectory);

        FrameLimits limits = Limit(64, 36, 3, FrameGeometry.ExpectedSlotStride(64, 36, 3));
        string segmentPath = Path.Combine(directory, "segment.bin");
        CreateSegment(segmentPath, Session, limits);
        var meta = new List<string>
        {
            "session=" + Session,
            "width=" + limits.WidthMax.ToString(CultureInfo.InvariantCulture),
            "height=" + limits.HeightMax.ToString(CultureInfo.InvariantCulture),
            "max_planes=" + limits.MaxPlanes.ToString(CultureInfo.InvariantCulture),
            "slot_stride=" + limits.SlotStride.ToString(CultureInfo.InvariantCulture),
        };

        using (FrameSegment segment = FrameSegment.Open(segmentPath, Expectations(limits), limits))
        {
            var writer = new FrameSlotWriter(limits);
            for (ulong id = 1; id <= 5; id++)
            {
                byte[] slot = writer.BuildSlot(id, Planes(limits, id));
                segment.Publish(slot);
                File.WriteAllBytes(Path.Combine(slotsDirectory, "slot-" + id + ".bin"), slot);
                if (id == 3)
                {
                    byte taken;
                    byte[] image;
                    True(TryTake(segment, out taken, out image), "take after frame 3");
                    File.WriteAllBytes(Path.Combine(directory, "taken-3.bin"), image);
                }
            }

            segment.Flush();
            meta.Add("mailbox=" + segment.LoadMailbox().Encode().ToString(CultureInfo.InvariantCulture));
        }

        var tcp = new TcpFrameQueue(limits);
        using (var sender = new FrameSender(tcp, limits))
        {
            for (int index = 0; index < 3; index++)
            {
                sender.Submit(Planes(limits, (ulong)(6 + index)));
            }

            using (var output = new MemoryStream())
            {
                True(sender.TryWriteTcp(output), "tcp write");
                File.WriteAllBytes(Path.Combine(directory, "tcp.bin"), output.ToArray());
            }

            meta.Add("tcp_coalesced=" + tcp.FramesCoalesced.ToString(CultureInfo.InvariantCulture));
            meta.Add("last_frame_id=" + sender.LastFrameId.ToString(CultureInfo.InvariantCulture));
        }

        File.WriteAllLines(Path.Combine(directory, "meta.txt"), meta);
        Console.WriteLine("emitted " + directory);
    }

    // ---- slot bytes ------------------------------------------------------

    private static void SlotMatchesFixture()
    {
        FrameLimits limits = Limit(4, 2, 3, 1024);
        var writer = new FrameSlotWriter(limits);
        byte[] slot = writer.BuildSlot(
            1,
            new List<FramePlane>
            {
                new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, new byte[32]),
            });
        EqualBytes(FixtureSlot("slot/one-color-plane"), slot, "one colour plane");
    }

    private static void ThreePlanesMatchFixture()
    {
        FrameLimits limits = Limit(4, 2, 3, 1024);
        var writer = new FrameSlotWriter(limits);
        byte[] slot = writer.BuildSlot(
            9,
            new List<FramePlane>
            {
                new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, new byte[32]),
                new FramePlane(PlanePurpose.StainMask, PlaneFormat.R8, new byte[8]),
                new FramePlane(PlanePurpose.OilLayer, PlaneFormat.Rgba8, new byte[32]),
            });
        EqualBytes(FixtureSlot("slot/three-planes"), slot, "three planes");
    }

    private static void BottomLeftMatchesFixture()
    {
        FrameLimits limits = Limit(4, 2, 3, 1024);
        var writer = new FrameSlotWriter(limits);
        byte[] slot = writer.BuildSlot(
            1,
            new List<FramePlane>
            {
                new FramePlane(
                    PlanePurpose.SceneColor,
                    PlaneFormat.Rgba8,
                    PlaneOrigin.BottomLeft,
                    new byte[32],
                    false),
            });
        EqualBytes(FixtureSlot("slot/bottom-left"), slot, "bottom-left origin");
    }

    private static void GeometryMatchesProtocol()
    {
        Equal(4096u, FrameGeometry.PlaneStride(1024, PlaneFormat.Rgba8), "RGBA stride");
        Equal(1024u, FrameGeometry.PlaneStride(1023, PlaneFormat.R8), "R8 padded stride");
        Equal(2359424u, FrameGeometry.ExpectedSlotStride(1024, 576, 1), "1024x576 colour");
        Equal(
            FrameConstants.MaxSlotStride,
            FrameGeometry.ExpectedSlotStride(1024, 1024, 1),
            "a full 4 MiB colour plane is the maximum stride");
        True(
            FrameGeometry.ExpectedSlotStride(1024, 1024, 3) > FrameConstants.MaxSlotStride,
            "three maximum planes cannot be negotiated");
    }

    private static void FrameIdsIncrease()
    {
        FrameLimits limits = Limit(4, 2, 1, 1024);
        var queue = new TcpFrameQueue(limits);
        using (var sender = new FrameSender(queue, limits))
        {
            Equal(0UL, sender.LastFrameId, "no frame yet");
            sender.Submit(Planes(limits, 1));
            sender.Submit(Planes(limits, 2));
            Equal(2UL, sender.LastFrameId, "two frames");
        }
    }

    private static void FrameIdsMayHaveGaps()
    {
        FrameLimits limits = Limit(4, 2, 1, 1024);
        var writer = new FrameSlotWriter(limits);
        ValidatedFrame first = FrameValidation.ValidateSlot(
            writer.BuildSlot(1, Planes(limits, 1)),
            limits);
        ValidatedFrame later = FrameValidation.ValidateSlot(
            writer.BuildSlot(5, Planes(limits, 5)),
            limits);
        True(later.IsNewerThan(first.FrameId), "a gap still increases the id");
    }

    private static void RejectsBadPlaneInput()
    {
        FrameLimits limits = Limit(4, 2, 3, 1024);
        var writer = new FrameSlotWriter(limits);
        Throws<ProtocolException>(
            () => writer.BuildSlot(0, Planes(limits, 1)),
            "frame id 0");
        Throws<ProtocolException>(
            () => writer.BuildSlot(1, new List<FramePlane>()),
            "no planes");
        Throws<ProtocolException>(
            () => writer.BuildSlot(
                1,
                new List<FramePlane>
                {
                    new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, new byte[31]),
                }),
            "short pixels");
        Throws<ProtocolException>(
            () => writer.BuildSlot(
                1,
                new List<FramePlane>
                {
                    new FramePlane(PlanePurpose.StainMask, PlaneFormat.R8, new byte[8]),
                }),
            "no colour plane");
        Throws<ProtocolException>(
            () => writer.BuildSlot(
                1,
                new List<FramePlane>
                {
                    new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, new byte[32]),
                    new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, new byte[32]),
                }),
            "duplicate purpose");
        Throws<ProtocolException>(
            () => writer.BuildSlot(
                1,
                new List<FramePlane>
                {
                    new FramePlane(PlanePurpose.SceneColor, PlaneFormat.R8, new byte[8]),
                }),
            "R8 colour plane");
        Throws<ProtocolException>(
            () => writer.BuildSlot(
                1,
                new List<FramePlane>
                {
                    new FramePlane(PlanePurpose.StainMask, PlaneFormat.Rgba8, new byte[32]),
                }),
            "RGBA stain mask");
        Throws<ProtocolException>(
            () => writer.BuildSlot(
                1,
                new List<FramePlane>
                {
                    new FramePlane(PlanePurpose.StainMask, PlaneFormat.R8, PlaneOrigin.TopLeft, new byte[8], true),
                }),
            "premultiplied R8");

        var onePlane = new FrameSlotWriter(Limit(4, 2, 1, 1024));
        Throws<ProtocolException>(
            () => onePlane.BuildSlot(
                1,
                new List<FramePlane>
                {
                    new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, new byte[32]),
                    new FramePlane(PlanePurpose.StainMask, PlaneFormat.R8, new byte[8]),
                }),
            "more planes than negotiated");

        var small = new FrameSlotWriter(Limit(64, 64, 1, 192));
        Throws<ProtocolException>(
            () => small.BuildSlot(
                1,
                new List<FramePlane>
                {
                    new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, new byte[64 * 64 * 4]),
                }),
            "plane does not fit the slot");
    }

    private static void RejectsBadLimits()
    {
        Throws<ProtocolException>(() => new FrameSlotWriter(Limit(0, 2, 1, 1024)), "zero width");
        Throws<ProtocolException>(() => new FrameSlotWriter(Limit(1025, 2, 1, 4194432)), "width over 1024");
        Throws<ProtocolException>(() => new FrameSlotWriter(Limit(4, 2, 4, 1024)), "too many planes");
        Throws<ProtocolException>(() => new FrameSlotWriter(Limit(4, 2, 1, 191)), "stride below minimum");
        Throws<ProtocolException>(() => new FrameSlotWriter(Limit(4, 2, 1, 1025)), "stride not aligned");
    }

    // ---- segment ---------------------------------------------------------

    private static void SegmentPublishesFrames()
    {
        using (var temp = new TempDirectory())
        {
            FrameLimits limits = Limit(8, 4, 1, FrameGeometry.ExpectedSlotStride(8, 4, 1));
            string path = Path.Combine(temp.Path, "frame.bin");
            CreateSegment(path, Session, limits);
            using (FrameSegment segment = FrameSegment.Open(path, Expectations(limits), limits))
            {
                var writer = new FrameSlotWriter(limits);
                Mailbox before = segment.LoadMailbox();
                Equal(Mailbox.Initial.Encode(), before.Encode(), "initial mailbox");
                for (ulong id = 1; id <= 3; id++)
                {
                    byte[] slot = writer.BuildSlot(id, Planes(limits, id));
                    byte slotIndex = segment.Publish(slot);
                    Mailbox published = segment.LoadMailbox();
                    True(published.New, "NEW after publish");
                    Equal(slotIndex, published.Back, "back is the published slot");
                    Equal(before.Front, published.Front, "front does not move on publish");
                    before = published;

                    Mailbox taken = segment.CompareExchangeMailbox(published, published.Take());
                    Equal(published.Encode(), taken.Encode(), "take exchange");
                    Equal(id, FrameValidation.ValidateSlot(segment.ReadSlot(slotIndex), limits).FrameId, "slot id");
                    before = segment.LoadMailbox();
                }
            }
        }
    }

    private static void SegmentKeepsNewestFrame()
    {
        using (var temp = new TempDirectory())
        {
            FrameLimits limits = Limit(8, 4, 1, FrameGeometry.ExpectedSlotStride(8, 4, 1));
            string path = Path.Combine(temp.Path, "frame.bin");
            CreateSegment(path, Session, limits);
            using (FrameSegment segment = FrameSegment.Open(path, Expectations(limits), limits))
            {
                var writer = new FrameSlotWriter(limits);
                segment.Publish(writer.BuildSlot(1, Planes(limits, 1)));
                segment.Publish(writer.BuildSlot(2, Planes(limits, 2)));
                Mailbox mailbox = segment.LoadMailbox();
                Equal(2UL, FrameValidation.ValidateSlot(segment.ReadSlot(mailbox.Back), limits).FrameId, "newest wins");

                byte taken;
                byte[] image;
                True(TryTake(segment, out taken, out image), "take newest");
                Equal(2UL, FrameValidation.ValidateSlot(image, limits).FrameId, "took the newest");
                False(segment.LoadMailbox().New, "NEW clears after take");
            }
        }
    }

    private static void SegmentRejectsMismatchedIdentity()
    {
        using (var temp = new TempDirectory())
        {
            FrameLimits limits = Limit(8, 4, 1, FrameGeometry.ExpectedSlotStride(8, 4, 1));
            string path = Path.Combine(temp.Path, "frame.bin");
            CreateSegment(path, Session, limits);
            Throws<ProtocolException>(
                () => FrameSegment.Open(
                    path,
                    new SegmentExpectations
                    {
                        Session = "fedcba9876543210fedcba9876543210",
                        SlotStride = limits.SlotStride,
                        SegmentSize = SegmentSize(limits),
                    },
                    limits),
                "wrong session");
            Throws<ProtocolException>(
                () => FrameSegment.Open(
                    path,
                    new SegmentExpectations
                    {
                        Session = Session,
                        SlotStride = limits.SlotStride + 64,
                        SegmentSize = SegmentSize(limits) + 192,
                    },
                    limits),
                "wrong stride");
            Throws<ProtocolException>(
                () => FrameSegment.Open(
                    path,
                    new SegmentExpectations
                    {
                        Session = Session,
                        SlotStride = limits.SlotStride,
                        SegmentSize = SegmentSize(limits) + 64,
                    },
                    limits),
                "wrong size");
        }
    }

    private static void SegmentExchangesUnderContention()
    {
        using (var temp = new TempDirectory())
        {
            FrameLimits limits = Limit(16, 9, 1, FrameGeometry.ExpectedSlotStride(16, 9, 1));
            string path = Path.Combine(temp.Path, "frame.bin");
            CreateSegment(path, Session, limits);
            using (FrameSegment segment = FrameSegment.Open(path, Expectations(limits), limits))
            {
                const int frames = 200;
                var writer = new FrameSlotWriter(limits);
                Exception producerError = null;
                Exception consumerError = null;
                ulong lastSeen = 0;
                var consumer = new Thread(() =>
                {
                    try
                    {
                        while (lastSeen < frames)
                        {
                            byte taken;
                            byte[] image;
                            if (!TryTake(segment, out taken, out image))
                            {
                                Thread.SpinWait(100);
                                continue;
                            }

                            ValidatedFrame frame = FrameValidation.ValidateSlot(image, limits);
                            if (frame.FrameId <= lastSeen)
                            {
                                throw new Exception("stale frame " + frame.FrameId);
                            }

                            lastSeen = frame.FrameId;
                        }
                    }
                    catch (Exception error)
                    {
                        consumerError = error;
                    }
                });
                var producer = new Thread(() =>
                {
                    try
                    {
                        for (ulong id = 1; id <= frames; id++)
                        {
                            segment.Publish(writer.BuildSlot(id, Planes(limits, id)));
                        }
                    }
                    catch (Exception error)
                    {
                        producerError = error;
                    }
                });

                consumer.Start();
                producer.Start();
                True(producer.Join(TimeSpan.FromSeconds(60)), "producer finished");
                True(consumer.Join(TimeSpan.FromSeconds(60)), "consumer finished");
                if (producerError != null)
                {
                    throw producerError;
                }

                if (consumerError != null)
                {
                    throw consumerError;
                }

                Equal((ulong)frames, lastSeen, "every frame arrived in order");
            }
        }
    }

    // ---- tcp -------------------------------------------------------------

    private static void TcpQueueCoalesces()
    {
        FrameLimits limits = Limit(8, 4, 1, FrameGeometry.ExpectedSlotStride(8, 4, 1));
        var writer = new FrameSlotWriter(limits);
        var queue = new TcpFrameQueue(limits);
        queue.Submit(writer.BuildSlot(1, Planes(limits, 1)));
        queue.Submit(writer.BuildSlot(2, Planes(limits, 2)));
        queue.Submit(writer.BuildSlot(3, Planes(limits, 3)));
        Equal(3UL, queue.FramesSubmitted, "submitted");
        Equal(2UL, queue.FramesCoalesced, "coalesced");

        using (var output = new MemoryStream())
        {
            True(queue.TryWrite(output), "first write");
            False(queue.TryWrite(output), "nothing left");
            byte[] record = output.ToArray();
            byte[] slot = TcpFrameQueue.DecodeRecord(record, limits.SlotStride);
            Equal(3UL, FrameValidation.ValidateSlot(slot, limits).FrameId, "newest record");
        }
    }

    private static void TcpRecordCarriesFrameHeader()
    {
        FrameLimits limits = Limit(4, 2, 3, 1024);
        var writer = new FrameSlotWriter(limits);
        byte[] slot = writer.BuildSlot(7, new List<FramePlane>
        {
            new FramePlane(PlanePurpose.SceneColor, PlaneFormat.Rgba8, new byte[32]),
        });
        byte[] record = TcpFrameQueue.EncodeRecord(slot, limits.SlotStride);
        Equal((byte)'U', record[0], "magic 0");
        Equal((byte)'K', record[1], "magic 1");
        Equal((byte)'M', record[2], "magic 2");
        Equal((byte)'C', record[3], "magic 3");
        Equal((byte)RecordKind.Frame, record[4], "kind");
        Equal((byte)0, record[5], "flags");
        Equal((ushort)0, (ushort)(record[6] | (record[7] << 8)), "reserved");
        Equal((uint)slot.Length, (uint)(record[8] | (record[9] << 8) | (record[10] << 16) | (record[11] << 24)), "length");
        Equal(7UL, FrameValidation.ValidateSlot(
            TcpFrameQueue.DecodeRecord(record, limits.SlotStride),
            limits).FrameId, "payload frame id");
    }

    // ---- no win32 --------------------------------------------------------

    private static void FramePathHasNoWin32()
    {
        string root = FindRepositoryRoot();
        string[] files =
        {
            "FramePlane.cs",
            "FrameSlotWriter.cs",
            "FrameSegment.cs",
            "TcpFrameQueue.cs",
            "FrameSender.cs",
        };
        string[] forbidden =
        {
            "kernel32",
            "user32",
            "CreateFileMapping",
            "MapViewOfFile",
            "UnmapViewOfFile",
            "CloseHandle",
        };
        foreach (string file in files)
        {
            string path = Path.Combine(root, "plugin", "UKMC.Plugin.Core", file);
            string text = File.ReadAllText(path).ToLowerInvariant();
            foreach (string word in forbidden)
            {
                True(
                    text.IndexOf(word.ToLowerInvariant(), StringComparison.Ordinal) < 0,
                    file + " contains " + word);
            }
        }
    }

    // ---- helpers ---------------------------------------------------------

    private static FrameLimits Limit(ushort width, ushort height, byte maxPlanes, uint stride)
    {
        return new FrameLimits
        {
            WidthMax = width,
            HeightMax = height,
            MaxPlanes = maxPlanes,
            SlotStride = stride,
        };
    }

    private static List<FramePlane> Planes(FrameLimits limits, ulong seed)
    {
        var planes = new List<FramePlane>
        {
            new FramePlane(
                PlanePurpose.SceneColor,
                PlaneFormat.Rgba8,
                Pixels(limits.WidthMax, limits.HeightMax, PlaneFormat.Rgba8, seed)),
        };
        if (limits.MaxPlanes >= 2)
        {
            planes.Add(new FramePlane(
                PlanePurpose.StainMask,
                PlaneFormat.R8,
                Pixels(limits.WidthMax, limits.HeightMax, PlaneFormat.R8, seed)));
        }

        if (limits.MaxPlanes >= 3)
        {
            planes.Add(new FramePlane(
                PlanePurpose.OilLayer,
                PlaneFormat.Rgba8,
                Pixels(limits.WidthMax, limits.HeightMax, PlaneFormat.Rgba8, seed + 1)));
        }

        return planes;
    }

    private static byte[] Pixels(uint width, uint height, PlaneFormat format, ulong seed)
    {
        int length = (int)FrameGeometry.PlaneLength(width, height, format);
        var pixels = new byte[length];
        for (int index = 0; index < length; index++)
        {
            pixels[index] = (byte)((index * 31 + (int)seed * 17) & 0xFF);
        }

        return pixels;
    }

    private static SegmentExpectations Expectations(FrameLimits limits)
    {
        return new SegmentExpectations
        {
            Session = Session,
            SlotStride = limits.SlotStride,
            SegmentSize = SegmentSize(limits),
        };
    }

    private static ulong SegmentSize(FrameLimits limits)
    {
        return FrameConstants.Slot0Offset + 3UL * limits.SlotStride;
    }

    private static void CreateSegment(string path, string session, FrameLimits limits)
    {
        var header = new SegmentHeader
        {
            Version = 1,
            HeaderSize = FrameConstants.SegmentHeaderSize,
            EndianMarker = FrameConstants.EndianMarker,
            LayoutVersion = FrameConstants.LayoutVersion,
            SlotCount = FrameConstants.SlotCount,
            SlotHeaderSize = FrameConstants.SlotHeaderSize,
            SlotStride = limits.SlotStride,
            SegmentSize = SegmentSize(limits),
            SessionId = Hex.DecodeHex(session),
            Reserved = 0,
        };
        var bytes = new byte[header.SegmentSize];
        byte[] encoded = header.Encode();
        Array.Copy(encoded, bytes, encoded.Length);
        File.WriteAllBytes(path, bytes);
        if (!OperatingSystem.IsWindows())
        {
            // The mod creates the mapping 0600 and the segment refuses anything looser.
            File.SetUnixFileMode(
                path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static bool TryTake(FrameSegment segment, out byte slot, out byte[] image)
    {
        while (true)
        {
            Mailbox mailbox = segment.LoadMailbox();
            if (!mailbox.New)
            {
                slot = 0;
                image = null;
                return false;
            }

            Mailbox observed = segment.CompareExchangeMailbox(mailbox, mailbox.Take());
            if (observed.Encode() != mailbox.Encode())
            {
                continue;
            }

            slot = mailbox.Back;
            image = segment.ReadSlot(slot);
            return true;
        }
    }

    private static byte[] FixtureSlot(string name)
    {
        string directory = FindFixtureDirectory();
        JsonValue document = JsonParser.Parse(File.ReadAllBytes(Path.Combine(directory, "frames.json")));
        foreach (JsonValue value in ((JsonArray)document).Items)
        {
            var testCase = (JsonObject)value;
            if (((JsonString)testCase.Get("name")).Value == name)
            {
                return Hex.DecodeHex(((JsonString)testCase.Get("payload_hex")).Value);
            }
        }

        throw new Exception("fixture " + name + " not found");
    }

    private static string FindFixtureDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            string nested = Path.Combine(directory.FullName, "protocol", "fixtures");
            if (File.Exists(Path.Combine(nested, "frames.json")))
            {
                return nested;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("protocol/fixtures not found above " + AppContext.BaseDirectory);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "plugin", "UKMC.Plugin.Core", "FrameSegment.cs")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("repository root not found above " + AppContext.BaseDirectory);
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

    private static void False(bool value, string what)
    {
        True(!value, what);
    }

    private static void EqualBytes(byte[] expected, byte[] actual, string what)
    {
        Equal(expected.Length, actual.Length, what + " length");
        for (int index = 0; index < expected.Length; index++)
        {
            if (expected[index] != actual[index])
            {
                throw new Exception(
                    what + ": byte " + index + " expected 0x" + expected[index].ToString("x2")
                    + ", got 0x" + actual[index].ToString("x2"));
            }
        }
    }

    private static void Throws<T>(System.Action action, string what) where T : Exception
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

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            this.Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "ukmc-frame-test-" + Guid.NewGuid().ToString("n"));
            Directory.CreateDirectory(this.Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(this.Path, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
