using Slender.Engine;
using Slender.Engine.Config;

namespace Slender.Tests.Engine;

public class StoreAppPathTests
{
    private const string Root = @"C:\Program Files\WindowsApps\";
    private const string Id = "0123456789abc";
    private const string Family = "Contoso.Snip.Tool_" + Id;

    private static string Full(string version, string arch = "x64", string resource = "") => $"Contoso.Snip.Tool_{version}_{arch}_{resource}_{Id}";

    private static (string, string) Package(string version, string arch = "x64", string resource = "") => (Full(version, arch, resource), Root + Full(version, arch, resource));

    private static string Exe(string version, string arch = "x64") => Root + Full(version, arch) + @"\Sub\app.exe";

    private static string Resolve(string target, params (string, string)[] installed) =>
        StoreAppPath.Current(target, family => family == Family ? installed : [], _ => true);

    [Fact]
    public void Newest_version_is_chosen_by_number_not_text() =>
        Assert.Equal(Exe("11.100.0.0"), Resolve(Exe("11.2.0.0"), Package("11.9.0.0"), Package("11.100.0.0"), Package("11.20.0.0")));

    [Fact]
    public void Other_architectures_and_resource_packages_are_ignored() =>
        Assert.Equal(Exe("2.0.0.0"), Resolve(Exe("1.0.0.0"), Package("9.0.0.0", "arm64"), Package("9.0.0.0", resource: "split.scale-200"), Package("2.0.0.0")));

    [Fact]
    public void A_resource_id_is_kept() =>
        Assert.Equal(Root + Full("2.0.0.0", "neutral", "r") + @"\a.exe", Resolve(Root + Full("1.0.0.0", "neutral", "r") + @"\a.exe", Package("2.0.0.0", "neutral", "r")));

    [Fact]
    public void The_new_path_comes_from_Windows_not_from_the_old_string() =>
        Assert.Equal(@"D:\WindowsApps\x\Sub\app.exe", Resolve(Exe("1.0.0.0"), (Full("2.0.0.0"), @"D:\WindowsApps\x")));

    [Fact]
    public void The_stored_version_being_newest_returns_the_target()
    {
        string target = Exe("2.0.0.0").ToLowerInvariant();
        Assert.Same(target, StoreAppPath.Current(target, _ => [Package("2.0.0.0"), Package("1.0.0.0")], _ => false));
    }

    [Fact]
    public void Missing_file_in_the_new_version_leaves_the_target() =>
        Assert.Equal(Exe("1.0.0.0"), StoreAppPath.Current(Exe("1.0.0.0"), _ => [Package("2.0.0.0")], _ => false));

    [Fact]
    public void Nothing_installed_or_a_failing_call_leaves_the_target()
    {
        Assert.Equal(Exe("1.0.0.0"), Resolve(Exe("1.0.0.0")));
        Assert.Equal(Exe("1.0.0.0"), StoreAppPath.Current(Exe("1.0.0.0"), _ => throw new EntryPointNotFoundException(), _ => true));
        Assert.Equal(Exe("1.0.0.0"), StoreAppPath.Current(Exe("1.0.0.0"), _ => [Package("2.0.0.0")], _ => throw new UnauthorizedAccessException()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("calc.exe")]
    [InlineData(@"C:\Windows\notepad.exe")]
    [InlineData("https://example.com/a")]
    [InlineData(@"shell:AppsFolder\Contoso.Snip.Tool_0123456789abc!App")]
    [InlineData(@"C:\Users\someone\AppData\Local\Microsoft\WindowsApps\app.exe")]
    [InlineData(@"C:\Users\someone\AppData\Local\Microsoft\WindowsApps\Contoso.Snip.Tool_0123456789abc\app.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\")]
    [InlineData(@"C:\Program Files\WindowsApps\Contoso_1.0.0.0_x64__0123456789abc")]
    [InlineData(@"C:\Program Files\WindowsApps\Contoso_1.0.0.0_x64__0123456789abc\")]
    [InlineData(@"C:\Program Files\WindowsApps\Contoso_1.0_x64__0123456789abc\a.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Contoso_new_x64__0123456789abc\a.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Contoso_1.0.0.0__ _0123456789abc\a.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\Contoso_1.0.0.0_x64__short\a.exe")]
    [InlineData(@"C:\Program Files\WindowsApps\_1.0.0.0_x64__0123456789abc\a.exe")]
    public void Other_targets_never_ask_Windows(string? target)
    {
        int calls = 0;
        Assert.Equal(target, StoreAppPath.Current(target!, _ => { calls++; return []; }, _ => true));
        Assert.Equal(0, calls);
        Assert.Equal(target, StoreAppPath.Current(target!));
    }

    [Fact]
    public void Executor_opens_the_resolved_path()
    {
        var shell = new FakeShell();
        var ex = new ActionExecutor(new FakeExcel(), new FakeForeground(), shell: shell, resolve: t => t + ".new");
        ex.Execute(new ActionSpec.Launch("app", "-x"), true);
        Assert.Equal([("app.new", (string?)"-x")], shell.Opened);
    }

    [Fact]
    public void A_macro_launch_opens_the_resolved_path()
    {
        var shell = new FakeShell();
        var input = new Slender.Engine.Macros.WindowsMacroInput(shell, resolve: t => t == "app" ? "app.new" : t);
        input.Launch("app", "-x");
        Assert.Equal([("app.new", (string?)"-x")], shell.Opened);
    }

    [Fact]
    public void Windows_lists_the_packages_of_a_family()
    {
        var found = StoreAppPath.Installed("Microsoft.Windows.ShellExperienceHost_cw5n1h2txyewy"); // part of every Windows desktop
        Assert.NotEmpty(found);
        Assert.All(found, package =>
        {
            Assert.StartsWith("Microsoft.Windows.ShellExperienceHost_", package.FullName);
            Assert.True(Directory.Exists(package.Path));
        });
    }

    [Fact]
    public void An_unknown_family_has_no_packages()
    {
        Assert.Empty(StoreAppPath.Installed("Slender.NoSuchApp_0123456789abc"));
        string target = @"C:\Program Files\WindowsApps\Slender.NoSuchApp_1.0.0.0_x64__0123456789abc\a.exe";
        Assert.Equal(target, StoreAppPath.Current(target));
    }
}
