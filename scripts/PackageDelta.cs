using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace DsControl.Desktop.Updates;

// Build-time only. Index one anchor per 4 KiB and extend verified matches across
// alignment changes. Linear scan, with at most one block comparison per position.
public static class PackageDelta
{
    private const int Block = 4096;

    public static void Create(string desktop, string service, string msi, string patch, string check)
    {
        var files = new[] { File.ReadAllBytes(msi), File.ReadAllBytes(desktop), File.ReadAllBytes(service) };
        var anchors = new Dictionary<ulong, (byte File, int Offset)>();
        for (byte f = 1; f <= 2; f++)
        {
            var file = files[f];
            for (var i = 0; i <= file.Length - Block; i += Block)
            {
                var key = BitConverter.ToUInt64(file, i);
                if (key != 0) anchors.TryAdd(key, (f, i));
            }
        }
        var target = files[0];
        using (var writer = new BinaryWriter(File.Open(patch, FileMode.CreateNew, FileAccess.Write)))
        {
            writer.Write(0x31445344);
            var start = 0;
            void WriteLiteral(int end)
            {
                if (end == start) return;
                writer.Write((byte)0);
                writer.Write(end - start);
                writer.Write(target, start, end - start);
            }

            for (var pos = 0; pos <= target.Length - Block; pos++)
            {
                if (!anchors.TryGetValue(BitConverter.ToUInt64(target, pos), out var match)) continue;
                var file = files[match.File];
                if (!file.AsSpan(match.Offset, Block).SequenceEqual(target.AsSpan(pos, Block))) continue;
                var offset = match.Offset;
                while (pos > start && offset > 0 && target[pos - 1] == file[offset - 1])
                {
                    pos--;
                    offset--;
                }
                WriteLiteral(pos);
                var length = Block;
                while (offset + length < file.Length && pos + length < target.Length &&
                    target[pos + length] == file[offset + length]) length++;
                writer.Write(match.File);
                writer.Write(length);
                writer.Write(offset);
                start = pos + length;
                pos = start - 1;
            }
            WriteLiteral(target.Length);
        }
        using var source1 = File.OpenRead(desktop);
        using var source2 = File.OpenRead(service);
        using var delta = File.OpenRead(patch);
        using var result = File.Open(check, FileMode.CreateNew, FileAccess.Write);
        DeltaPatch.Apply(source1, source2, delta, result, target.Length, CancellationToken.None);
    }
}
