using System.Diagnostics;
using HPD.Environment.HostProcess.Sessions;
using Xunit;

namespace HPD.Environment.HostProcess.Tests.Sessions;

public sealed class SessionAccountSetupTests
{
    private static SessionAccountSetupOptions Options(string? password = "s3cret pass'word", bool autoLogin = false) =>
        new("hpdagent", 501, "/tmp/build/hpd-session-launcher", ["/tmp/build/hpd-computer-helper"], password, autoLogin);

    [Fact]
    public void The_script_creates_the_account_only_when_missing_and_proves_its_password()
    {
        var script = SessionAccountSetup.RootScript(Options());
        Assert.Contains("if ! /usr/bin/dscl . -read \"/Users/$account\" UniqueID", script);
        Assert.Contains("/usr/sbin/sysadminctl -addUser \"$account\"", script);
        Assert.Contains("/usr/bin/dscl . -authonly", script);
        Assert.DoesNotContain("-admin", script);
    }

    [Fact]
    public void Without_a_password_a_missing_account_is_an_error_not_a_guess()
    {
        var script = SessionAccountSetup.RootScript(Options(password: null));
        Assert.DoesNotContain("sysadminctl -addUser", script);
        Assert.Contains("no password was given to create it", script);
    }

    [Fact]
    public void Root_never_writes_inside_the_accounts_home()
    {
        var script = SessionAccountSetup.RootScript(Options());
        foreach (var line in script.Split('\n').Where(l => l.Contains("$home/", StringComparison.Ordinal) && !l.TrimStart().StartsWith('#')))
        {
            var writes = line.Contains("mkdir") || line.Contains("tee ") || line.Contains("touch") || line.Contains("plutil") || line.Contains("chmod 755");
            if (writes) Assert.Contains("as_account", line);
        }
        Assert.Contains("if [ -L \"$home\" ]", script);
    }

    [Fact]
    public void The_launcher_and_the_programs_get_one_installed_path_each()
    {
        var script = SessionAccountSetup.RootScript(Options());
        Assert.Contains("/usr/bin/install -o root -g wheel -m 755 '/tmp/build/hpd-session-launcher' '/usr/local/libexec/hpd/hpd-session-launcher'", script);
        Assert.Contains("'/usr/local/libexec/hpd/hpd-computer-helper'", script);
        Assert.Equal("/usr/local/libexec/hpd/hpd-computer-helper", SessionAccountSetup.InstalledPath("/x/y/hpd-computer-helper"));
    }

    [Fact]
    public void The_launch_agent_lets_the_owner_in_and_listens_in_the_accounts_home()
    {
        var script = SessionAccountSetup.RootScript(Options());
        Assert.Contains("<string>/usr/local/libexec/hpd/hpd-session-launcher</string><string>--allow-uid</string><string>501</string>", script);
        Assert.Contains("<string>/Users/hpdagent/.hpd-session/launcher.sock</string>", script);
    }

    [Fact]
    public void Every_other_home_gets_the_deny_entry_once()
    {
        var script = SessionAccountSetup.RootScript(Options());
        Assert.Contains("grep -q \"user:$account deny \" || /bin/chmod +a 'user:hpdagent deny list,search,readattr,readextattr,readsecurity'", script);
        Assert.Contains("case \"$name\" in \"$account\"|Shared|Guest|.*) continue", script);
    }

    [Fact]
    public void Auto_login_is_only_there_when_asked()
    {
        Assert.DoesNotContain("-autologin", SessionAccountSetup.RootScript(Options()));
        Assert.Contains("/usr/sbin/sysadminctl -autologin set", SessionAccountSetup.RootScript(Options(autoLogin: true)));
    }

    [Theory]
    [InlineData("Agent")]
    [InlineData("root")]
    [InlineData("a b")]
    [InlineData("../x")]
    [InlineData("")]
    public void Account_names_are_short_names_and_not_system_accounts(string name) =>
        Assert.Throws<ArgumentException>(() => SessionAccountSetup.RootScript(Options() with { Account = name }));

    [Fact]
    public void The_scripts_are_valid_bash()
    {
        if (OperatingSystem.IsWindows()) return;
        foreach (var script in new[]
                 {
                     SessionAccountSetup.RootScript(Options()),
                     SessionAccountSetup.RootScript(Options(password: null, autoLogin: true)),
                     SessionAccountSetup.RemoveScript("hpdagent", deleteAccount: true),
                 })
        {
            var path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, script);
                using var bash = Process.Start(new ProcessStartInfo("/bin/bash", ["-n", path]) { RedirectStandardError = true })!;
                var error = bash.StandardError.ReadToEnd();
                bash.WaitForExit();
                Assert.True(bash.ExitCode == 0, error);
            }
            finally { File.Delete(path); }
        }
    }

    [Fact]
    public void Remove_takes_the_entries_back_and_the_account_only_when_asked()
    {
        var keep = SessionAccountSetup.RemoveScript("hpdagent", deleteAccount: false);
        Assert.Contains("/bin/chmod -a 'user:hpdagent deny list,search,readattr,readextattr,readsecurity'", keep);
        Assert.Contains("launchctl bootout", keep);
        Assert.DoesNotContain("-deleteUser", keep);
        Assert.Contains("-deleteUser", SessionAccountSetup.RemoveScript("hpdagent", deleteAccount: true));
    }

    [Fact]
    public void Desktop_programs_are_signed_with_fixed_identifiers_and_the_hardened_runtime()
    {
        var developerId = SessionAccountSetup.SignArguments("/b/hpd-computer-helper", "Developer ID Application: HPD (TEAM123456)");
        Assert.Equal(["--force", "--sign", "Developer ID Application: HPD (TEAM123456)", "--identifier", "dev.hpd.computer-helper",
            "--options", "runtime", "--timestamp", "/b/hpd-computer-helper"], developerId);
        var local = SessionAccountSetup.SignArguments("/b/hpd-session-launcher", "Apple Development: me", "/k.keychain");
        Assert.Contains("dev.hpd.session-launcher", local);
        Assert.Contains("--timestamp=none", local);
        Assert.Equal("/k.keychain", local[local.ToList().IndexOf("--keychain") + 1]);
    }

    [Fact]
    public void A_generated_password_is_long_and_typeable()
    {
        var p = SessionAccountSetup.NewPassword();
        Assert.Equal(24, p.Length);
        Assert.Matches("^[a-zA-Z2-9]+$", p);
        Assert.NotEqual(p, SessionAccountSetup.NewPassword());
    }

    [Theory]
    [InlineData("drwxr-x---+ 15 alice  staff  480 Dec 20 10:00 /Users/alice\n 0: user:hpdagent deny list,search,readattr,readextattr,readsecurity\n 1: group:everyone deny delete", true)]
    [InlineData("drwxr-x---+ 15 alice  staff  480 Dec 20 10:00 /Users/alice\n 0: group:everyone deny delete", false)]
    [InlineData("drwxr-x---+ 15 alice  staff  480 Dec 20 10:00 /Users/alice\n 0: user:hpdagent2 deny list,search", false)]
    [InlineData("drwxr-x---+ 15 alice  staff  480 Dec 20 10:00 /Users/alice\n 0: user:hpdagent deny delete", false)]
    public void A_home_is_closed_only_by_a_deny_entry_for_that_account_covering_list_and_search(string listing, bool closed) =>
        Assert.Equal(closed, SessionAccounts.DeniesLookingInside(listing, "hpdagent"));

    [Fact]
    public void Each_program_that_needs_permissions_becomes_a_probe()
    {
        var probe = Assert.Single(SessionLauncherCli.Probes(["/usr/local/libexec/hpd/hpd-computer-helper"]));
        Assert.Equal(["/usr/local/libexec/hpd/hpd-computer-helper", "--check-permissions"], probe.Command);
        Assert.Contains("Accessibility and Screen Recording", probe.Fix);
    }
}
