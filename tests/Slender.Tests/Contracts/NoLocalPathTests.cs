using System.Diagnostics;
using System.Text;

namespace Slender.Tests.Contracts;

/// <summary>
/// scripts/Test-NoLocalPath.ps1 keeps this PC's user name and paths out of a release. The planted text is made from the
/// environment at run time and is never shown: a failure names the case number only.
/// </summary>
public class NoLocalPathTests
{
    private const string Driver = """
        param($Script, $Base)
        $kinds = 'user name (UTF-8)', 'user name (UTF-16)', 'profile path (UTF-8)', 'repo folder (UTF-8)', 'bare user name (UTF-8)', 'does not exist', 'is empty'
        foreach ($n in 1..10) {
            $allow = @{}
            if ($n -eq 9) { $allow.Allow = $env:USERPROFILE }
            $global:LASTEXITCODE = 99
            $out = ''
            try { $out = & $Script -Folder (Join-Path $Base $n) @allow *>&1 | Out-String }
            catch { $global:LASTEXITCODE = 98 } # the guard broke off: a wrong answer for this case, not the end of the run
            $found = @($kinds | Where-Object { $out -match ('(?<!bare )' + [regex]::Escape($_)) }) -join ';'
            "$n|$LASTEXITCODE|$found"
        }
        """;

    [Fact]
    public void The_path_guard_finds_what_is_planted_and_passes_a_clean_folder()
    {
        string user = Environment.GetEnvironmentVariable("USERNAME") ?? "";
        string profile = Environment.GetEnvironmentVariable("USERPROFILE") ?? "";
        Assert.True(user.Length > 0 && profile.Length > 0, "USERNAME and USERPROFILE are needed");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Slender.slnx"))) root = root.Parent;
        Assert.NotNull(root);

        string dir = Directory.CreateTempSubdirectory("slender-guard-").FullName;
        try
        {
            string cases = Path.Combine(dir, "cases");
            void Plant(int n, string name, string text, Encoding encoding)
            {
                string folder = Directory.CreateDirectory(Path.Combine(cases, n.ToString())).FullName;
                File.WriteAllBytes(Path.Combine(folder, name), encoding.GetBytes(text));
            }

            var utf8 = new UTF8Encoding(false);
            string inPath = $@"X:\made-up\{user}\file.txt";
            Plant(1, "a.txt", "nothing of this PC", utf8);
            Plant(2, "a.txt", inPath, utf8);
            Plant(3, "a.bin", inPath, Encoding.Unicode);
            Plant(4, "a.txt", profile, utf8);
            Plant(5, "a.pdb", $"<{user}>", utf8); // no slash: only a .pdb stores a path in pieces
            Plant(6, "a.dll", $"<{user}>", utf8);
            Directory.CreateDirectory(Path.Combine(cases, "7"));
            // 8 is never made
            Plant(9, "a.txt", profile, utf8);
            Plant(10, "a.txt", Path.Combine(root.FullName, "made-up.cs"), utf8); // the script's own repo folder; other kinds may hit too
            string driver = Path.Combine(dir, "driver.ps1");
            File.WriteAllText(driver, Driver);

            string[] lines = Run(driver, Path.Combine(root.FullName, "scripts", "Test-NoLocalPath.ps1"), cases);

            Assert.Equal(10, lines.Length);
            var wrong = new List<string>(); // "case|exit|kinds", none of which holds planted text
            void Case(int n, int exit, string? kind)
            {
                string[] parts = lines[n - 1].Split('|');
                if (parts[1] != exit.ToString() || (kind is not null && !parts[2].Split(';').Contains(kind))) wrong.Add(lines[n - 1]);
            }

            Case(1, 0, null);
            Case(2, 1, "user name (UTF-8)");
            Case(3, 1, "user name (UTF-16)");
            Case(4, 1, "profile path (UTF-8)");
            Case(5, 1, "bare user name (UTF-8)");
            Case(6, 0, null);
            Case(7, 1, "is empty");
            Case(8, 1, "does not exist");
            Case(9, 0, null);
            Case(10, 1, "repo folder (UTF-8)");
            Assert.True(wrong.Count == 0, "cases " + string.Join(", ", wrong));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>One pwsh for all cases, without a window; killed with its children after 60 s. Its error text is never shown: it can hold paths.</summary>
    private static string[] Run(params string[] driverAndArguments)
    {
        var start = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string a in (string[])["-NoProfile", "-NonInteractive", "-File", .. driverAndArguments]) start.ArgumentList.Add(a);

        Process? process = null;
        try
        {
            process = Process.Start(start);
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }

        Assert.True(process is not null, "pwsh (PowerShell 7) is needed and could not be started");
        using (process)
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(), errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
            {
                process.Kill(entireProcessTree: true);
                Assert.Fail("pwsh did not end within 60 s");
            }

            Assert.True(Task.WaitAll([output, errors], TimeSpan.FromSeconds(10)), "pwsh output did not close");
            Assert.True(process.ExitCode == 0, "the driver script failed");
            return output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
    }
}
