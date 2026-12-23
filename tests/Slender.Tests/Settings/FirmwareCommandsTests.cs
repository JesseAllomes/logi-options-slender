using Slender.Settings.Logic;

namespace Slender.Tests.Settings;

public class FirmwareCommandsTests
{
    private const string Pf = @"C:\Program Files";
    private const string Exe = @"C:\Program Files\LogiOptionsPlus\logioptionsplus_updater.exe";

    [Fact]
    public void Install_line_is_the_agreed_one()
    {
        Assert.Equal(
            "install --id Logitech.OptionsPlus --exact --source winget --silent --accept-package-agreements "
            + "--accept-source-agreements --disable-interactivity --override \"/quiet /analytics No /flow No /sso No /update Yes "
            + "/dfu Yes /backlight No /logivoice No /aipromptbuilder No /device-recommendation No /smartactions No /actions-ring No\"",
            FirmwareCommands.InstallArguments);
        Assert.DoesNotContain("hash", FirmwareCommands.InstallArguments);
        Assert.Equal("https://www.logitech.com/software/logi-options-plus", FirmwareCommands.DownloadUrl);
    }

    [Fact]
    public void Scripts_and_their_command_lines()
    {
        Assert.Contains("-StartupType Manual", FirmwareCommands.SwitchOnScript);
        Assert.Contains("Start-Service", FirmwareCommands.SwitchOnScript);
        string line = FirmwareCommands.PowerShellArguments(FirmwareCommands.SwitchOnScript);
        Assert.StartsWith("-NoProfile -WindowStyle Hidden -EncodedCommand ", line);
        Assert.Equal(FirmwareCommands.SwitchOnScript,
            System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(line[(line.LastIndexOf(' ') + 1)..])));
    }

    [Fact]
    public void Registered_uninstaller_is_split_and_its_arguments_kept_as_they_are()
    {
        var c = FirmwareCommands.UninstallCommand($"\"{Exe}\" --uninstall --full  \"--x=a b\" --shadow", Pf, p => @"\\?\" + p);
        Assert.Equal((Exe, "--uninstall --full  \"--x=a b\" --shadow"), c);
        Assert.Equal((Exe, ""), FirmwareCommands.UninstallCommand($"\"{Exe}\"", Pf, p => p));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"C:\Program Files\LogiOptionsPlus\u.exe --uninstall")]
    [InlineData("\"C:\\Program Files\\LogiOptionsPlus\\u.exe")]
    [InlineData("\"C:\\Program Files\\LogiOptionsPlus\\u.exe\"x")]
    [InlineData("\"C:\\Windows\\u.exe\"")]
    [InlineData("\"C:\\Program Files (x86)\\Logi\\u.exe\"")]
    [InlineData("\"C:\\Program FilesX\\u.exe\"")]
    [InlineData("\"C:\\Program Files\\..\\Windows\\u.exe\"")]
    [InlineData("\"C:\\Program Files\\.. \\u.exe\"")]
    [InlineData("\"C:\\Program Files\\LOGIOP~1\\u.exe\"")]
    [InlineData("\"D:\\Program Files\\Logi\\u.exe\"")]
    [InlineData("\"\\\\server\\share\\u.exe\"")]
    [InlineData("\"u.exe\"")]
    [InlineData("\"C:Program Files\\u.exe\"")]
    [InlineData("\"C:\\Program Files/..\\u.exe\"")]
    [InlineData("\"C:\\Program Files\\Logi\\u.cmd\"")]
    [InlineData("\"C:\\Program Files\\Logi\\u.cmd:x.exe\"")]
    [InlineData("MsiExec.exe /X{00000000-0000-0000-0000-000000000000}")]
    public void Anything_else_is_refused(string? registered) =>
        Assert.Null(FirmwareCommands.UninstallCommand(registered, Pf, p => p));

    [Theory]
    [InlineData(@"C:\Users\Public\u.exe")]
    [InlineData(@"\\?\UNC\server\share\u.exe")]
    [InlineData(@"C:\Program Files (x86)\u.exe")]
    [InlineData(@"C:\Program Files\Logi\u.txt")]
    [InlineData(null)]
    public void A_link_that_leads_out_is_refused(string? final) =>
        Assert.Null(FirmwareCommands.UninstallCommand($"\"{Exe}\" --uninstall", Pf, _ => final));

    [Fact]
    public void Product_code_must_be_a_guid()
    {
        const string code = "{1A2B3C4D-0000-1111-2222-333344445555}";
        Assert.Equal(code, FirmwareCommands.ProductCode(code, null));
        Assert.Equal(code, FirmwareCommands.ProductCode("Logi Plugin Service", "MsiExec.exe /I" + code));
        Assert.Null(FirmwareCommands.ProductCode("Logi Plugin Service", "\"C:\\x.exe\" /remove"));
        Assert.Null(FirmwareCommands.ProductCode("{not-a-guid}", null));
        Assert.Null(FirmwareCommands.ProductCode("name", "MsiExec.exe /X{1A2B} & calc"));
        Assert.Equal("/x " + code, FirmwareCommands.MsiRemoveArguments(code));
    }

    [Fact]
    public void Exit_codes()
    {
        Assert.Equal(ActionOutcome.Ok, FirmwareCommands.ElevatedResult(0).Outcome);
        Assert.Equal(ActionOutcome.Ok, FirmwareCommands.ElevatedResult(3010).Outcome);
        Assert.Equal(ActionOutcome.Declined, FirmwareCommands.ElevatedResult(1223).Outcome);
        Assert.Equal(ActionOutcome.Declined, FirmwareCommands.ElevatedResult(1602).Outcome);
        Assert.Equal(new ActionResult(ActionOutcome.Failed, 5), FirmwareCommands.ElevatedResult(5));
        Assert.Equal(ActionOutcome.Declined, FirmwareCommands.ElevatedResult(unchecked((int)0x800704C7)).Outcome);
    }

    [Theory]
    [InlineData("logioptionsplus_installer", null, true)]
    [InlineData("LogiOptionsPlus_Installer_x64", null, true)]
    [InlineData("logioptionsplus_updater", null, false)]
    [InlineData("logioptionsplus_updater", @"C:\Program Files\LogiOptionsPlus\logioptionsplus_updater.exe", false)]
    [InlineData("logioptionsplus_updater", @"C:\Windows\Temp\x\logioptionsplus_updater.exe", true)]
    [InlineData("logioptionsplus_updater", @"C:\Program Files\LogiOptionsPlusX\logioptionsplus_updater.exe", true)]
    [InlineData("logioptionsplus_agent", @"C:\Temp\a.exe", false)]
    public void What_counts_as_the_installer(string name, string? path, bool installer) =>
        Assert.Equal(installer, FirmwareCommands.IsInstaller(name, path, @"C:\Program Files\LogiOptionsPlus"));

    [Theory]
    [InlineData("--uninstall --full --shadow", true)]
    [InlineData("--UNINSTALL", true)]
    [InlineData("--run-as-service", false)]
    [InlineData("--uninstaller-check", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void The_uninstaller_in_the_Options_folder_is_known_by_its_switch(string? arguments, bool uninstaller)
    {
        const string folder = @"C:\Program Files\LogiOptionsPlus", exe = folder + @"\logioptionsplus_updater.exe";
        string? line = arguments is null ? null : $"\"{exe}\" {arguments}";
        Assert.Equal(uninstaller, FirmwareCommands.IsInstaller("logioptionsplus_updater", exe, folder, line));
        Assert.Equal(!uninstaller, FirmwareRows.QuitMayEnd("logioptionsplus_updater", exe, folder, line));
    }

    [Fact]
    public void The_switch_off_looks_for_the_installer_before_it_ends_anything()
    {
        string script = OptionsPlusState.SquashScript;
        int look = script.IndexOf("if ($busy) { exit 1618 }", StringComparison.Ordinal);
        Assert.InRange(look, 1, script.IndexOf("Stop-Service", StringComparison.Ordinal));
        Assert.True(look < script.IndexOf("Stop-Process", StringComparison.Ordinal));
        Assert.Contains("--uninstall", script[..look]);
        Assert.Contains("logioptionsplus_installer", script[..look]);
        Assert.Equal(ActionOutcome.Failed, FirmwareCommands.ElevatedResult(1618).Outcome);
    }

    [Theory]
    [InlineData("winget", FirmwareCommands.InstallArguments, true)]
    [InlineData("WinGet", "upgrade --id logitech.optionsplus", true)]
    [InlineData("winget", "upgrade --all", false)]
    [InlineData("winget", null, false)]
    [InlineData("notepad", "Logitech.OptionsPlus", false)]
    public void A_winget_that_fetches_Options_plus_counts_as_the_installer(string name, string? line, bool installer) =>
        Assert.Equal(installer, FirmwareCommands.IsInstaller(name, null, @"C:\Program Files\LogiOptionsPlus", line));
}
