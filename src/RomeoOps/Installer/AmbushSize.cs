using System.IO.Compression;

namespace RomeoOps.Installer;

// Fork: optional bigger RE:DONE ambushes that scale with player count.
// The mod is a few small scripts, so it ships inside the EXE.
public static class AmbushSize
{
    public const string Mod = "ROMEO - REDone Ambush Size (player scaling)";
    private static readonly string Script = Path.Combine("gamedata", "scripts", "romeo_ambush.script");

    public static bool Enabled(ExistingStack stack) => File.ReadLines(stack.Profile)
        .Any(line => line.StartsWith('+') && IsCopy(stack.Layout, line[1..]));

    public static void Set(ExistingStack stack, bool on)
    {
        var layout = stack.Layout;
        using var gate = SavedRun.Lock(layout);
        CoopAddon.RequireIdle(layout);
        if (on) Extract(layout);

        var encoding = ModlistEditor.EncodingFor(stack.Profile);
        var lines = File.ReadAllLines(stack.Profile, encoding).ToList();
        lines.RemoveAll(line => line.Length > 1 && line[1..] == Mod);
        // Two copies would overwrite each other, so switch off any that was added by hand.
        for (var i = 0; i < lines.Count; i++)
            if (lines[i].StartsWith('+') && IsCopy(layout, lines[i][1..])) lines[i] = "-" + lines[i][1..];
        // Straight after the launcher's own group, which has to stay first.
        var at = lines.FindLastIndex(line => line.Length > 1 &&
            (line[1..] == CoopAddon.LauncherSeparator || Pins.PriorityMods.Contains(line[1..]))) + 1;
        if (Directory.Exists(Path.Combine(layout.Gamma, "mods", Mod)))
            lines.Insert(Math.Max(at, lines.TakeWhile(line => line.StartsWith('#')).Count()), (on ? "+" : "-") + Mod);
        Directory.CreateDirectory(layout.Backups);
        File.Copy(stack.Profile, Path.Combine(layout.Backups, "modlist-ambush-" + Guid.NewGuid().ToString("N") + ".txt"));
        File.WriteAllLines(stack.Profile, lines, encoding);
    }

    private static bool IsCopy(InstallLayout layout, string name) =>
        File.Exists(Path.Combine(layout.Gamma, "mods", name, Script));

    internal static void Extract(InstallLayout layout)
    {
        var work = Path.Combine(layout.Staging, "ambush-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var resource = typeof(AmbushSize).Assembly.GetManifestResourceStream("extras.ambush-size.zip")
                ?? throw new InvalidDataException("This launcher build is missing the Ambush Size mod."))
            using (var zip = new ZipArchive(resource, ZipArchiveMode.Read))
                zip.ExtractToDirectory(work);
            var folder = Path.Combine(layout.Gamma, "mods", Mod);
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            Directory.Move(work, folder);
        }
        finally { if (Directory.Exists(work)) Directory.Delete(work, true); }
    }
}
