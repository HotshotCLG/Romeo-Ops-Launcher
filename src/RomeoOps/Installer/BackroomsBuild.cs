using System.Diagnostics;
using System.Text;

namespace RomeoOps.Installer;

// Fork: Private Backrooms ships scripts that build its rooms from the installed map files.
internal static class BackroomsBuild
{
    public const string Script = "private_backrooms.script";

    // Only the release whose build scripts were looked over is allowed to run them.
    private const string ReviewedSha256 = "986a36371fcd6506faf899badfe2fe88210eef8a0deff9e95e8df1437d38932a";

    public static async Task Run(ExistingStack stack, string source, string installed, string sha256,
        Action<string> report, CancellationToken token)
    {
        if (!sha256.Equals(ReviewedSha256, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Private Backrooms has a new release. Ask for an updated launcher before installing it.");
        var prepare = Path.Combine(source, "tools", "prepare.ps1");
        if (!File.Exists(prepare)) throw new InvalidDataException("Private Backrooms is missing tools\\prepare.ps1.");

        report("Building the backroom rooms. This can take several minutes...");
        // Keep an earlier build from being read back in as the original map.
        var levels = Path.Combine(installed, "gamedata", "levels");
        var aside = levels + ".aside";
        var moved = Directory.Exists(levels);
        if (moved) Directory.Move(levels, aside);
        try
        {
            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = source,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in new[]
            {
                "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", prepare,
                "-AnomalyDir", stack.Layout.Anomaly,
                "-GammaDir", stack.Layout.Gamma,
                "-Profile", Path.GetFileName(Path.GetDirectoryName(stack.Profile))!
            }) start.ArgumentList.Add(arg);

            var log = new StringBuilder();
            void Keep(object sender, DataReceivedEventArgs e) { if (e.Data != null) lock (log) log.AppendLine(e.Data); }
            using var process = new Process { StartInfo = start };
            process.OutputDataReceived += Keep;
            process.ErrorDataReceived += Keep;
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { process.Kill(true); throw; }
            process.WaitForExit();

            var built = Path.Combine(source, "pack", "Private_backrooms", "gamedata");
            if (process.ExitCode != 0 || !Directory.Exists(built))
            {
                Directory.CreateDirectory(stack.Layout.Backups);
                var saved = Path.Combine(stack.Layout.Backups, "backrooms-build.log");
                File.WriteAllText(saved, log.ToString());
                throw new IOException("Building the backrooms failed. See " + saved);
            }
            foreach (var file in Directory.EnumerateFiles(built, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(source, "gamedata", Path.GetRelativePath(built, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to, true);
            }
            Directory.Delete(Path.Combine(source, "pack"), true);
            var work = Path.Combine(source, "build");
            if (Directory.Exists(work)) Directory.Delete(work, true);
        }
        finally { if (moved && Directory.Exists(aside)) Directory.Move(aside, levels); }
    }
}
