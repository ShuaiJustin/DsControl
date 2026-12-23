using System;
using System.IO;
using System.Threading;

namespace DsControl.Desktop.Updates;

// DSD1: each record is a literal or an offset into one of the two installed files.
// No filenames, commands or destination paths are accepted from a patch.
internal static class DeltaPatch
{
    public static void Apply(Stream desktop, Stream service, Stream delta, Stream result, long size, CancellationToken token)
    {
        using var reader = new BinaryReader(delta, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != 0x31445344) throw new InvalidDataException("Unknown patch.");
        var buffer = new byte[65536];
        var remaining = size;
        var records = 0;
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var source = reader.ReadByte() switch
            {
                0 => delta,
                1 => desktop,
                2 => service,
                _ => throw new InvalidDataException("Unknown source.")
            };
            var length = reader.ReadInt32();
            if (length <= 0 || length > remaining || ++records > 300000)
                throw new InvalidDataException("Invalid block.");
            if (source != delta)
            {
                var offset = reader.ReadInt32();
                if (offset < 0 || offset > source.Length - length)
                    throw new InvalidDataException("Invalid range.");
                source.Position = offset;
            }
            remaining -= length;
            while (length > 0)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(length, buffer.Length);
                source.ReadExactly(buffer, 0, count);
                result.Write(buffer, 0, count);
                length -= count;
            }
        }
        if (delta.Position != delta.Length) throw new InvalidDataException("Unexpected trailing data.");
    }
}
