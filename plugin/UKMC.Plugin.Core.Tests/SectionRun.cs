// SPDX-License-Identifier: MIT
// Replays a file of wire records through the real BlockWorld and mesher and
// writes the triangles out, so the Python drop model can run on real meshes.

using System;
using System.Globalization;
using System.IO;
using System.Text;
using UKMC.Plugin;
using UKMC.Plugin.Core;
using UKMC.Protocol;

internal static class SectionRun
{
    /// <summary>
    /// Read length-framed control records (world, block_def, section) from
    /// `input` and write `section sx sy sz` plus one line of nine vertex
    /// coordinates per triangle to `output`.
    /// </summary>
    public static int Run(string input, string output)
    {
        var world = new BlockWorld();
        using (var stream = new FileStream(input, FileMode.Open, FileAccess.Read))
        {
            var records = new ControlRecords(stream);
            while (true)
            {
                Record record;
                try
                {
                    record = records.Read(RecordContext.Control());
                }
                catch (EndOfStreamException)
                {
                    break;
                }

                if (record.Kind == RecordKind.Section)
                {
                    world.AddSection(record.Payload);
                    continue;
                }

                Message message = Message.Decode(record.Payload);
                var opened = message as World;
                if (opened != null)
                {
                    world.Open(opened);
                    continue;
                }

                var block = message as BlockDef;
                if (block != null)
                {
                    world.Define(block);
                }
            }
        }

        var text = new StringBuilder();
        SectionKey key;
        SectionMesh mesh;
        while (world.TryTakeNearest(out key, out mesh))
        {
            text.Append("section ").Append(key.X).Append(' ').Append(key.Y).Append(' ')
                .Append(key.Z).Append('\n');
            for (int triangle = 0; triangle + 2 < mesh.Triangles.Count; triangle += 3)
            {
                for (int corner = 0; corner < 3; corner++)
                {
                    int vertex = mesh.Triangles[triangle + corner] * 3;
                    text.Append(mesh.Vertices[vertex].ToString("R", CultureInfo.InvariantCulture))
                        .Append(' ')
                        .Append(mesh.Vertices[vertex + 1].ToString("R", CultureInfo.InvariantCulture))
                        .Append(' ')
                        .Append(mesh.Vertices[vertex + 2].ToString("R", CultureInfo.InvariantCulture))
                        .Append(' ');
                }

                text.Append('\n');
            }
        }

        File.WriteAllText(output, text.ToString());
        return 0;
    }
}
