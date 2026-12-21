using System.Text;
using System.Text.RegularExpressions;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>What <c>hpd-session-launcher setup</c> sets up on Windows.</summary>
/// <param name="Account">The agent account's name; created when it does not exist (then <paramref name="Password"/> is required).</param>
/// <param name="OwnerSid">The user whose processes may start processes in the account's session (the one running setup).</param>
/// <param name="Launcher">The hpd-session-launcher binary to install.</param>
/// <param name="Programs">Programs to install next to it (the computer helper): readable by the account, writable only by administrators.</param>
/// <param name="Password">The new account's password, or the existing one's new password.</param>
/// <param name="Port">The agent listener's port (loopback use only).</param>
public sealed record WindowsSessionAccountSetupOptions(
    string Account,
    string OwnerSid,
    string Launcher,
    IReadOnlyList<string> Programs,
    string? Password = null,
    int Port = 3390,
    string InstallDirectory = WindowsSessionAccountSetup.DefaultInstallDirectory);

/// <summary>
/// The one-time, administrator part of a Windows agent account (<see cref="ProcessInteractivePolicy.SessionAccount"/>),
/// as a PowerShell script shown before it runs. Windows Server only: a client edition runs one interactive session at
/// a time, so a second one would take the user's. Running it again is safe.
/// <list type="number">
/// <item>A standard local account (never an administrator), in Remote Desktop Users.</item>
/// <item>A Remote Desktop listener of its own (<see cref="WindowsAgentListener.Name"/>), a copy of RDP-Tcp on another
/// port, with every redirection refused, above all the clipboard (fDisableClip): with it, rdpclip would join the
/// agent session's clipboard to the client's, which is the user's. The unit logs its session off when it ends.
/// No firewall rule opens the port: it serves loopback.</item>
/// <item>The launcher and the programs under Program Files, where the account can run them and not change them.</item>
/// <item>The launcher started at the account's logon, in its session (a scheduled task), admitting only the owner.</item>
/// <item>Server Manager not opened at logon: it would take the foreground in every agent session.</item>
/// </list>
/// The owner's part, storing the account's password in the owner's Credential Manager for the RDP client, is not in
/// the script: it runs as the owner (<see cref="WindowsSessions.StorePassword"/>). Windows profiles are closed to
/// other standard users already (only SYSTEM, Administrators and the owner have entries); setup checks it instead of
/// changing it.
/// </summary>
public static class WindowsSessionAccountSetup
{
    public const string DefaultInstallDirectory = @"C:\Program Files\HPD";

    private static readonly Regex AccountName = new("^[A-Za-z_][A-Za-z0-9_-]{0,19}$", RegexOptions.CultureInvariant);

    /// <summary>The scheduled task that starts the account's launcher at its logon.</summary>
    public static string TaskName(string account) => $"HPD session launcher ({account})";

    public static string InstalledPath(string program, string installDirectory = DefaultInstallDirectory) =>
        installDirectory.TrimEnd('\\') + "\\" + Path.GetFileName(program.Replace('\\', '/'));

    public static void Validate(WindowsSessionAccountSetupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!AccountName.IsMatch(options.Account))
            throw new ArgumentException($"'{options.Account}' is not a local account name (letters, digits, _ and -, at most 20).");
        if (options.Account.ToLowerInvariant() is "administrator" or "guest" or "defaultaccount" or "wdagutilityaccount" or "system")
            throw new ArgumentException($"'{options.Account}' is a built-in account.");
        if (!Regex.IsMatch(options.OwnerSid, "^S-1-5-21(-[0-9]+){4}$", RegexOptions.CultureInvariant))
            throw new ArgumentException($"'{options.OwnerSid}' is not a user's SID.");
        if (options.Password is { Length: 0 })
            throw new ArgumentException("An empty password could never log in over Remote Desktop.");
        if (options.Port is < 1024 or > 65535 or 3389)
            throw new ArgumentException($"The agent listener needs a port of its own (not {options.Port}).");
    }

    /// <summary>The script setup runs as an administrator (Windows PowerShell).</summary>
    public static string AdminScript(WindowsSessionAccountSetupOptions options)
    {
        Validate(options);
        var a = options.Account;
        var dir = options.InstallDirectory.TrimEnd('\\');
        var launcher = InstalledPath(options.Launcher, dir);
        var s = new StringBuilder();
        s.AppendLine("# hpd-session-launcher setup (Windows): the administrator part of an agent account. Safe to run again.");
        s.AppendLine("$ErrorActionPreference = 'Stop'");
        s.AppendLine($"$account = {Q(a)}; $owner = {Q(options.OwnerSid)}; $dir = {Q(dir)}; $port = {options.Port}");
        s.AppendLine("$qualified = \"$env:COMPUTERNAME\\$account\"");
        s.AppendLine();
        s.AppendLine("# 0. Windows Server: a client edition runs one interactive session at a time, and a second would take the user's.");
        s.AppendLine("if ((Get-CimInstance Win32_OperatingSystem).ProductType -eq 1) { throw 'agent sessions need Windows Server (this is a client edition)' }");
        s.AppendLine();
        s.AppendLine("# 1. The account: a standard user, never an administrator, allowed to log on over Remote Desktop.");
        s.AppendLine("$user = Get-LocalUser -Name $account -ErrorAction SilentlyContinue");
        if (options.Password is { } password)
        {
            s.AppendLine($"$password = ConvertTo-SecureString {Q(password)} -AsPlainText -Force");
            s.AppendLine("if (-not $user) { New-LocalUser -Name $account -Password $password -FullName \"HPD agent ($account)\" -Description 'HPD agent session account' -PasswordNeverExpires -UserMayNotChangePassword | Out-Null }");
            s.AppendLine("else { Set-LocalUser -Name $account -Password $password }");
        }
        else
        {
            s.AppendLine("if (-not $user) { throw \"there is no account $account, and no password was given to create it\" }");
        }
        s.AppendLine("$sid = (Get-LocalUser -Name $account).SID.Value");
        s.AppendLine("if ($sid -eq $owner) { throw \"$account is the owner; an agent account is another one\" }");
        s.AppendLine("if (Get-LocalGroupMember -SID 'S-1-5-32-544' | Where-Object { $_.SID.Value -eq $sid }) { throw \"$account is an administrator; an agent account is a standard user\" }");
        s.AppendLine("if (-not (Get-LocalGroupMember -SID 'S-1-5-32-555' | Where-Object { $_.SID.Value -eq $sid })) { Add-LocalGroupMember -SID 'S-1-5-32-555' -Member $account }");
        s.AppendLine();
        s.AppendLine($"# 2. The agent listener ({WindowsAgentListener.Name}): RDP-Tcp's copy on its own port, every redirection refused; the unit");
        s.AppendLine("#    logs its session off itself. No firewall rule opens the port: it serves loopback.");
        s.AppendLine("$ts = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Terminal Server'");
        s.AppendLine($"$key = \"$ts\\WinStations\\{WindowsAgentListener.Name}\"");
        s.AppendLine("Set-ItemProperty -Path $ts -Name fDenyTSConnections -Value 0 -Type DWord");
        s.AppendLine("$created = -not (Test-Path $key)");
        s.AppendLine("if ($created) { Copy-Item -Path \"$ts\\WinStations\\RDP-Tcp\" -Destination $key -Recurse }");
        s.AppendLine("$values = [ordered]@{");
        foreach (var (name, value) in ListenerValues(options.Port))
            s.AppendLine($"  {name} = {value}");
        s.AppendLine("}");
        s.AppendLine("$changed = $created");
        s.AppendLine("foreach ($v in $values.GetEnumerator()) {");
        s.AppendLine("  if ((Get-ItemProperty -Path $key -Name $v.Key -ErrorAction SilentlyContinue).($v.Key) -ne $v.Value) { $changed = $true }");
        s.AppendLine("  New-ItemProperty -Path $key -Name $v.Key -Value $v.Value -PropertyType DWord -Force | Out-Null");
        s.AppendLine("}");
        s.AppendLine("# A listener starts with the service: restarting it ends Remote Desktop sessions (not the console's).");
        s.AppendLine("if ($changed) { Restart-Service -Name TermService -Force; Start-Sleep -Seconds 3 }");
        s.AppendLine();
        s.AppendLine("# 3. The launcher and the programs under Program Files: the account runs them and cannot change them.");
        s.AppendLine("New-Item -ItemType Directory -Force -Path $dir | Out-Null");
        foreach (var program in options.Programs.Prepend(options.Launcher))
            s.AppendLine($"Copy-Item -Force -Path {Q(program)} -Destination {Q(InstalledPath(program, dir))}");
        s.AppendLine();
        s.AppendLine("# 4. The launcher starts at the account's logon, in its session, and admits only the owner.");
        s.AppendLine($"$action = New-ScheduledTaskAction -Execute {Q(launcher)} -Argument \"serve --account $account --allow-sid $owner\"");
        s.AppendLine("$trigger = New-ScheduledTaskTrigger -AtLogOn -User $qualified");
        s.AppendLine("$principal = New-ScheduledTaskPrincipal -UserId $qualified -LogonType Interactive -RunLevel Limited");
        s.AppendLine("$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -Priority 4");
        s.AppendLine($"Register-ScheduledTask -TaskPath '\\HPD\\' -TaskName {Q(TaskName(a))} -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null");
        s.AppendLine();
        s.AppendLine("# 5. Server Manager would open, and take the foreground, at every logon of the agent.");
        s.AppendLine("New-Item -Force -Path 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\Server\\ServerManager' | Out-Null");
        s.AppendLine("Set-ItemProperty -Path 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\Server\\ServerManager' -Name DoNotOpenAtLogon -Value 1 -Type DWord");
        s.AppendLine();
        s.AppendLine("Write-Output \"set up: $account ($sid), listener port $port\"");
        return s.ToString();
    }

    /// <summary>The agent listener's values: its port, NLA, every redirection refused.</summary>
    public static IReadOnlyList<(string Name, int Value)> ListenerValues(int port) =>
    [
        ("PortNumber", port),
        ("UserAuthentication", 1),          // NLA: the client proves the password before a session starts
        ("fDisableClip", 1),                // the clipboard: never joined to the client's (the user's)
        ("fDisableCdm", 1),                 // drives
        ("fDisableCpm", 1),                 // printers
        ("fDisableLPT", 1),
        ("fDisableCcm", 1),                 // COM ports
        ("fDisableAudioCapture", 1),
        ("fDisableCam", 1),                 // audio playback
        ("fInheritResetBroken", 0),
        // Asked for, but not honoured for this listener on Server 2025 (CI: the session stayed disconnected): the
        // unit logs its session off itself (WindowsAgentSession.DisposeAsync).
        ("fResetBroken", 1),
        ("fInheritMaxDisconnectionTime", 0),
        ("MaxDisconnectionTime", 60000),
        ("fInheritAutoReconnect", 0),
        ("fDisableAutoReconnect", 1),
    ];

    /// <summary>The script <c>hpd-session-launcher remove</c> runs as an administrator: the task and, on request, the account.</summary>
    public static string RemoveScript(string account, bool deleteAccount, bool removeListener)
    {
        Validate(new WindowsSessionAccountSetupOptions(account, "S-1-5-21-0-0-0-1000", "x", []));
        var s = new StringBuilder();
        s.AppendLine("$ErrorActionPreference = 'Continue'");
        s.AppendLine($"$account = {Q(account)}");
        s.AppendLine($"Unregister-ScheduledTask -TaskPath '\\HPD\\' -TaskName {Q(TaskName(account))} -Confirm:$false -ErrorAction SilentlyContinue");
        s.AppendLine("$session = (quser 2>$null | Select-String -Pattern \"^\\s*>?$account\\s\") -replace '^\\s*>?\\S+\\s+(\\S+\\s+)?(\\d+)\\s.*$','$2'");
        s.AppendLine("if ($session) { logoff $session }");
        if (removeListener)
        {
            s.AppendLine($"Remove-Item -Recurse -Force -Path 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Terminal Server\\WinStations\\{WindowsAgentListener.Name}' -ErrorAction SilentlyContinue");
            s.AppendLine("Restart-Service -Name TermService -Force");
        }
        if (deleteAccount)
            s.AppendLine("Remove-LocalUser -Name $account -ErrorAction SilentlyContinue");
        s.AppendLine("Write-Output \"removed: $account\"");
        return s.ToString();
    }

    /// <summary>A PowerShell single-quoted literal.</summary>
    internal static string Q(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>A generated password Windows' complexity rules accept: upper and lower case and digits, 24 characters.</summary>
    public static string NewPassword()
    {
        while (true)
        {
            var p = SessionAccountSetup.NewPassword();
            if (p.Any(char.IsUpper) && p.Any(char.IsLower) && p.Any(char.IsDigit)) return p;
        }
    }
}
