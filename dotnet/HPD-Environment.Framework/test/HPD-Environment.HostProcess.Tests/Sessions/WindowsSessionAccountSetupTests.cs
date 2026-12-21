using HPD.Environment.HostProcess.Sessions;
using Xunit;

namespace HPD.Environment.HostProcess.Tests.Sessions;

/// <summary>The Windows agent account's setup script and the RDP client's arguments (any OS: they are text).</summary>
public sealed class WindowsSessionAccountSetupTests
{
    private const string Owner = "S-1-5-21-1111111111-2222222222-3333333333-1001";

    private static WindowsSessionAccountSetupOptions Options(string? password = "s3cret pass'word") =>
        new("hpdagent", Owner, @"C:\build\hpd-session-launcher.exe", [@"C:\build\hpd-computer-helper.exe"], password);

    [Fact]
    public void The_script_refuses_a_client_edition_and_an_administrator_account()
    {
        var script = WindowsSessionAccountSetup.AdminScript(Options());
        Assert.Contains("ProductType -eq 1) { throw", script);
        Assert.Contains("Get-LocalGroupMember -SID 'S-1-5-32-544'", script);
        Assert.Contains("Add-LocalGroupMember -SID 'S-1-5-32-555'", script); // Remote Desktop Users, by SID (any language)
        Assert.DoesNotContain("S-1-5-32-544' -Member", script);
    }

    [Fact]
    public void The_account_is_created_only_when_missing_and_a_missing_one_needs_a_password()
    {
        Assert.Contains("if (-not $user) { New-LocalUser", WindowsSessionAccountSetup.AdminScript(Options()));
        var without = WindowsSessionAccountSetup.AdminScript(Options(password: null));
        Assert.DoesNotContain("New-LocalUser", without);
        Assert.Contains("no password was given to create it", without);
    }

    [Fact]
    public void A_password_is_quoted_as_a_powershell_literal() =>
        Assert.Contains("ConvertTo-SecureString 's3cret pass''word'", WindowsSessionAccountSetup.AdminScript(Options()));

    [Fact]
    public void The_listener_refuses_the_clipboard_and_every_redirection_and_ends_broken_sessions()
    {
        var values = WindowsSessionAccountSetup.ListenerValues(3390).ToDictionary(v => v.Name, v => v.Value);
        Assert.Equal(1, values["fDisableClip"]);
        foreach (var name in new[] { "fDisableCdm", "fDisableCpm", "fDisableLPT", "fDisableCcm", "fDisableAudioCapture", "fDisableCam" })
            Assert.Equal(1, values[name]);
        Assert.Equal(1, values["fResetBroken"]);
        Assert.Equal(0, values["fInheritResetBroken"]);
        Assert.Equal(1, values["UserAuthentication"]);
        Assert.Equal(3390, values["PortNumber"]);
        var script = WindowsSessionAccountSetup.AdminScript(Options());
        Assert.Contains($@"WinStations\{WindowsAgentListener.Name}", script);
        Assert.Contains("fDisableClip = 1", script);
        Assert.DoesNotContain("NetFirewallRule", script); // loopback only: nothing opens the port
    }

    [Fact]
    public void The_launcher_starts_at_the_accounts_logon_in_its_session_and_admits_only_the_owner()
    {
        var script = WindowsSessionAccountSetup.AdminScript(Options());
        Assert.Contains("New-ScheduledTaskTrigger -AtLogOn -User $qualified", script);
        Assert.Contains("-LogonType Interactive -RunLevel Limited", script);
        Assert.Contains("serve --account $account --allow-sid $owner", script);
        Assert.Contains($"$owner = '{Owner}'", script);
        Assert.Contains(@"-Destination 'C:\Program Files\HPD\hpd-session-launcher.exe'", script);
        Assert.Contains(@"-Destination 'C:\Program Files\HPD\hpd-computer-helper.exe'", script);
    }

    [Theory]
    [InlineData("Administrator")]
    [InlineData("guest")]
    [InlineData("has space")]
    [InlineData("a-name-longer-than-twenty")]
    public void Account_names_are_local_names_and_not_built_in_accounts(string name) =>
        Assert.Throws<ArgumentException>(() => WindowsSessionAccountSetup.AdminScript(Options() with { Account = name }));

    [Theory]
    [InlineData(3389)]
    [InlineData(80)]
    public void The_listener_gets_a_port_of_its_own(int port) =>
        Assert.Throws<ArgumentException>(() => WindowsSessionAccountSetup.AdminScript(Options() with { Port = port }));

    [Fact]
    public void The_rdp_client_connects_over_loopback_with_the_clipboard_off()
    {
        var args = WindowsAgentListener.ClientArguments("hpdagent", "pw", 3390, "HOST", (1280, 800));
        Assert.Contains("/v:127.0.0.1", args);
        Assert.Contains("/port:3390", args);
        Assert.Contains("-clipboard", args);
        Assert.Contains("/sec:nla", args);
        Assert.DoesNotContain(args, a => a.StartsWith("/drive", StringComparison.Ordinal) || a == "+clipboard");
    }

    [Fact]
    public void Generated_passwords_meet_windows_complexity()
    {
        for (var i = 0; i < 50; i++)
        {
            var p = WindowsSessionAccountSetup.NewPassword();
            Assert.True(p.Any(char.IsUpper) && p.Any(char.IsLower) && p.Any(char.IsDigit), p);
        }
    }

    [Fact]
    public void Remove_takes_the_task_back_and_the_account_and_listener_only_when_asked()
    {
        var keep = WindowsSessionAccountSetup.RemoveScript("hpdagent", deleteAccount: false, removeListener: false);
        Assert.Contains("Unregister-ScheduledTask", keep);
        Assert.DoesNotContain("Remove-LocalUser", keep);
        Assert.DoesNotContain("Remove-Item", keep);
        var all = WindowsSessionAccountSetup.RemoveScript("hpdagent", deleteAccount: true, removeListener: true);
        Assert.Contains("Remove-LocalUser", all);
        Assert.Contains($@"WinStations\{WindowsAgentListener.Name}", all);
    }
}
