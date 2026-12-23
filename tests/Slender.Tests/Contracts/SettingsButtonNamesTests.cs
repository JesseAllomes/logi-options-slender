using System.Text.RegularExpressions;

namespace Slender.Tests.Contracts;

/// <summary>
/// A button whose content is a panel or a glyph has no name for a screen reader unless the code gives it one.
/// The Settings window can't be opened in a test, so this reads its source.
/// </summary>
public sealed class SettingsButtonNamesTests
{
    /// <summary>Buttons the source check can't follow, each looked at by hand.</summary>
    private static readonly Dictionary<string, string> Checked = new()
    {
        ["CalibrationWindow.cs:_go"] = "its content is set to plain text later",
        ["MacroEditorWindow.cs:b"] = "MacroOps.PauseText and the text parameter are plain text",
        ["MainWindow.HeadsetStage.cs:button"] = "named through 'label', which is this button",
        ["MainWindow.Shortcuts.cs:toggleHidden"] = "its content is set to plain text later",
        ["MainWindow.Stage.cs:MakeLabelButton"] = "named when its label is filled in",
    };

    [Fact]
    public void Every_button_in_Settings_has_a_name_for_screen_readers()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Slender.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        string settings = Path.Combine(root.FullName, "src", "Slender.Settings");

        int seen = 0;
        var nameless = new List<string>();
        foreach (string path in Directory.EnumerateFiles(settings, "*.cs", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(settings, path);
            if (relative.StartsWith("obj", StringComparison.Ordinal) || relative.StartsWith("bin", StringComparison.Ordinal)) continue;
            string file = Path.GetFileName(path);
            string text = File.ReadAllText(path).ReplaceLineEndings("\n");
            foreach (Match made in Regex.Matches(text, @"(?:(\w+) (?:\?\?)?= )?new Button\b(?!\??\[)"))
            {
                seen++;
                string name = made.Groups[1].Value;
                int end = text.IndexOf("\n    }\n", made.Index, StringComparison.Ordinal);
                string rest = text[made.Index..(end < 0 ? text.Length : end)];
                string own = rest[..(rest.IndexOf(';') is var stop and >= 0 ? stop : rest.Length)];
                bool plainText = Regex.IsMatch(own, @"\bContent = (?:\w+ \? )?\$?""");
                string scope = name.StartsWith('_') ? text : rest;
                bool named = name.Length > 0 && Regex.IsMatch(scope, $@"AutomationProperties\.SetName\({name},");
                if (plainText || named || Checked.ContainsKey($"{file}:{name}") || Checked.ContainsKey($"{file}:{Method(text, made.Index)}")) continue;
                nameless.Add($"{file}:{text[..made.Index].Count(c => c == '\n') + 1} {name}");
            }
        }

        Assert.True(seen > 40, $"only {seen} buttons found: the check no longer reads the source");
        Assert.Empty(nameless);
    }

    /// <summary>The method the position is in: the last member declared before it.</summary>
    private static string Method(string text, int at) =>
        Regex.Matches(text[..at], @"\n    (?:private|public|internal|protected)[^\n=;]* (\w+)\([^\n]*\)").LastOrDefault()?.Groups[1].Value ?? string.Empty;
}
