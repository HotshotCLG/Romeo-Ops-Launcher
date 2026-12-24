using System.Buffers.Binary;
using System.Text;

namespace RomeoOps.Installer;

// Fork: optional low-res textures. Copies big DDS textures into one extra MO2 mod without their
// largest mip levels (no recompression). Original files are never modified.
public static class TextureShrinker
{
    public const string Mod = "zz-LowRes Textures";

    // start of the MO2 mod name -> largest texture size to keep
    private static readonly (string Mod, int Max)[] Targets =
    [
        ("xx-REPack GFY Texture Overhaul", 1024),
        ("xx-GFY for Anomaly", 1024),
        ("461- GAMMA Immaculate", 1024),
        ("xx-ROMEO Backpacks", 1024),
        ("xx-ROMEO Textures", 2048),
        ("xx-Rotten Life", 2048),
        ("xx-D6 Armory", 2048),
        ("xx-M.H.P. Hands Pack", 2048),
        ("xx-[Kmack] Handgun Expansion", 2048)
    ];

    public static bool Enabled(ExistingStack stack) => File.ReadLines(stack.Profile).Contains("+" + Mod);

    public static void Set(ExistingStack stack, bool on, Action<string> report, CancellationToken token)
    {
        var layout = stack.Layout;
        using var gate = SavedRun.Lock(layout);
        CoopAddon.RequireIdle(layout);
        if (on) Build(layout, stack.Profile, report, token);
        CoopAddon.RequireIdle(layout);
        Apply(layout, stack.Profile, on);
    }

    // First line of modlist.txt is the highest priority.
    internal static void Apply(InstallLayout layout, string profile, bool on)
    {
        var encoding = ModlistEditor.EncodingFor(profile);
        var lines = File.ReadAllLines(profile, encoding).ToList();
        lines.RemoveAll(l => l.Length > 1 && l[1..] == Mod);
        lines.Insert(lines.TakeWhile(l => l.StartsWith('#')).Count(), (on ? "+" : "-") + Mod);
        Directory.CreateDirectory(layout.Backups);
        File.Copy(profile, Path.Combine(layout.Backups, "modlist-textures-" + Guid.NewGuid().ToString("N") + ".txt"));
        File.WriteAllLines(profile, lines, encoding);
    }

    private static void Build(InstallLayout layout, string profile, Action<string> report, CancellationToken token)
    {
        var mods = Path.Combine(layout.Gamma, "mods");
        var work = Path.Combine(layout.Staging, "lowres-" + Guid.NewGuid().ToString("N"));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        try
        {
            // Highest priority first, so only the copy the game actually loads is shrunk.
            foreach (var line in File.ReadAllLines(profile, ModlistEditor.EncodingFor(profile)))
            {
                if (!line.StartsWith('+') || line[1..] == Mod) continue;
                var name = line[1..];
                var root = Path.Combine(mods, name, "gamedata", "textures");
                if (!Directory.Exists(root)) continue;
                var max = Targets.FirstOrDefault(t => name.StartsWith(t.Mod, StringComparison.Ordinal)).Max;
                if (max > 0) report("Shrinking " + name + "...");
                foreach (var file in Directory.EnumerateFiles(root, "*.dds", SearchOption.AllDirectories))
                {
                    token.ThrowIfCancellationRequested();
                    var relative = Path.GetRelativePath(root, file);
                    if (!seen.Add(relative) || max == 0) continue;
                    if (relative.StartsWith("ui" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                    if (Shrink(file, Path.Combine(work, "gamedata", "textures", relative), max)) count++;
                }
            }
            if (count == 0) throw new InvalidDataException("No textures needed shrinking.");
            var folder = Path.Combine(mods, Mod);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.Move(work, folder);
        }
        finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
    }

    private static uint Read(byte[] data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at));
    private static void Write(byte[] data, int at, long value) => BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(at), (uint)value);

    private static long LevelSize(int width, int height, int level, int block, int bits)
    {
        long w = Math.Max(1, width >> level), h = Math.Max(1, height >> level);
        return block > 0 ? (w + 3) / 4 * ((h + 3) / 4) * block : (w * bits + 7) / 8 * h;
    }

    // False when the file is left alone: already small, no mipmaps, or an unfamiliar layout.
    internal static bool Shrink(string source, string destination, int max)
    {
        // Anything under 1 MB is already small at these limits.
        if (new FileInfo(source).Length < 1024 * 1024) return false;
        var data = File.ReadAllBytes(source);
        if (Encoding.ASCII.GetString(data, 0, 4) != "DDS ") return false;
        int height = (int)Read(data, 12), width = (int)Read(data, 16), mips = (int)Read(data, 28);
        if (Math.Max(width, height) <= max || Read(data, 112) != 0) return false; // small, cube or volume

        int start = 128, block = 0, bits = 0;
        if ((Read(data, 80) & 4) != 0)
        {
            var code = Encoding.ASCII.GetString(data, 84, 4);
            if (code is "DXT1" or "ATI1" or "BC4U") block = 8;
            else if (code is "DXT3" or "DXT5" or "ATI2" or "BC5U") block = 16;
            else if (code == "DX10" && Read(data, 140) == 1)
            {
                start = 148;
                var format = Read(data, 128);
                if (format is (>= 70 and <= 72) or (>= 79 and <= 81)) block = 8;
                else if (format is (>= 73 and <= 78) or (>= 82 and <= 84) or (>= 94 and <= 99)) block = 16;
                else return false;
            }
            else return false;
        }
        else
        {
            bits = (int)Read(data, 88);
            if (bits is not (8 or 16 or 24 or 32)) return false;
        }

        var skip = 0;
        while (Math.Max(width >> skip, height >> skip) > max) skip++;
        if (mips <= skip || mips > 16) return false;

        long offset = start, total = start;
        for (var i = 0; i < mips; i++)
        {
            var size = LevelSize(width, height, i, block, bits);
            if (i < skip) offset += size;
            total += size;
        }
        if (total != data.Length) return false;

        int newWidth = Math.Max(1, width >> skip), newHeight = Math.Max(1, height >> skip);
        var header = data.AsSpan(0, start).ToArray();
        Write(header, 12, newHeight);
        Write(header, 16, newWidth);
        Write(header, 28, mips - skip);
        Write(header, 20, block > 0 ? LevelSize(newWidth, newHeight, 0, block, bits) : (newWidth * bits + 7) / 8);

        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var output = File.Create(destination);
        output.Write(header);
        output.Write(data.AsSpan((int)offset));
        return true;
    }
}
