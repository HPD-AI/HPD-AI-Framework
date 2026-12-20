using System.Text;
using System.Text.RegularExpressions;

namespace HPD.Environment.HostProcess.Sessions;

/// <summary>What <c>hpd-session-launcher setup</c> sets up.</summary>
/// <param name="Account">The agent account's short name; created when it does not exist (then <paramref name="Password"/> is required).</param>
/// <param name="OwnerUid">The user whose processes may start processes in the account's session (the one running setup).</param>
/// <param name="Launcher">The hpd-session-launcher binary to install.</param>
/// <param name="Programs">Programs that need Accessibility and Screen Recording in the session (the computer helper),
/// installed next to the launcher so their grants keep one path.</param>
/// <param name="Password">The new account's password, or the existing one's when <paramref name="AutoLogin"/> is set.</param>
/// <param name="AutoLogin">Log the account in at every boot (FileVault refuses this; setup reports it and goes on).</param>
public sealed record SessionAccountSetupOptions(
    string Account,
    uint OwnerUid,
    string Launcher,
    IReadOnlyList<string> Programs,
    string? Password = null,
    bool AutoLogin = false,
    string InstallDirectory = SessionAccountSetup.DefaultInstallDirectory);

/// <summary>
/// The one-time, administrator part of making an agent account (<see cref="ProcessInteractivePolicy.SessionAccount"/>),
/// as a script shown before it runs. Root never writes inside the account's home: everything there is done as the
/// account, so a symlink it planted cannot turn a root write into ownership of another file. Running it again is safe.
/// What it cannot do is the login and the two permission approvals, which only the user can give; setup guides those.
/// </summary>
public static class SessionAccountSetup
{
    public const string DefaultInstallDirectory = "/usr/local/libexec/hpd";

    private static readonly Regex AccountName = new("^[a-z_][a-z0-9_-]{0,30}$", RegexOptions.CultureInvariant);

    /// <summary>The ACL entry every other home gets: the account may not list, enter or read it.</summary>
    public static string DenyEntry(string account) => $"user:{account} deny list,search,readattr,readextattr,readsecurity";

    /// <summary>Where setup installs a program.</summary>
    public static string InstalledPath(string program, string installDirectory = DefaultInstallDirectory) =>
        Path.Combine(installDirectory, Path.GetFileName(program));

    public static void Validate(SessionAccountSetupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!AccountName.IsMatch(options.Account))
            throw new ArgumentException($"'{options.Account}' is not a short account name (lowercase letters, digits, _ and -).");
        if (options.Account is "root" or "daemon" or "nobody" or "Shared" or "Guest")
            throw new ArgumentException($"'{options.Account}' is a system account.");
        if (options.Password is { Length: 0 })
            throw new ArgumentException("An empty password could never log in.");
    }

    /// <summary>The script setup runs as root (bash).</summary>
    public static string RootScript(SessionAccountSetupOptions options)
    {
        Validate(options);
        var a = options.Account;
        var home = $"/Users/{a}";
        var dir = options.InstallDirectory;
        var launcher = InstalledPath(options.Launcher, dir);
        var plist = SessionLauncher.LaunchAgentPlist(launcher, home, [(int)options.OwnerUid], $"{home}/.hpd-session/launcher.log");
        var s = new StringBuilder();
        s.AppendLine("#!/bin/bash");
        s.AppendLine("# hpd-session-launcher setup: the administrator part of an agent account. Safe to run again.");
        s.AppendLine("set -euo pipefail");
        s.AppendLine($"account={Q(a)}; home={Q(home)}");
        s.AppendLine("as_account() { /usr/bin/sudo -u \"$account\" -- \"$@\"; }");
        s.AppendLine();
        s.AppendLine("# 1. The account: a standard user (not an administrator).");
        s.AppendLine("if ! /usr/bin/dscl . -read \"/Users/$account\" UniqueID >/dev/null 2>&1; then");
        if (options.Password is { } password)
        {
            s.AppendLine($"  /usr/sbin/sysadminctl -addUser \"$account\" -fullName {Q($"HPD agent ({a})")} -password {Q(password)} -home \"$home\"");
            s.AppendLine("  # sysadminctl's -password can silently not take under sudo: set it again and prove it.");
            s.AppendLine($"  /usr/bin/dscl . -passwd \"/Users/$account\" {Q(password)}");
            s.AppendLine($"  /usr/bin/dscl . -authonly \"$account\" {Q(password)} >/dev/null || {{ echo \"the new account's password does not authenticate\" >&2; exit 1; }}");
        }
        else
        {
            s.AppendLine("  echo \"there is no account $account, and no password was given to create it\" >&2; exit 1");
        }
        s.AppendLine("fi");
        s.AppendLine("[ -d \"$home\" ] || /usr/sbin/createhomedir -c -u \"$account\" >/dev/null");
        s.AppendLine("if [ -L \"$home\" ] || [ \"$(/usr/bin/stat -f %Su \"$home\")\" != \"$account\" ]; then echo \"$home is not a directory $account owns\" >&2; exit 1; fi");
        s.AppendLine();
        s.AppendLine($"# 2. The launcher and the programs that need permissions, at one path each (a grant is keyed to it).");
        s.AppendLine($"/usr/bin/install -d -o root -g wheel -m 755 {Q(dir)}");
        foreach (var program in options.Programs.Prepend(options.Launcher))
            s.AppendLine($"/usr/bin/install -o root -g wheel -m 755 {Q(program)} {Q(InstalledPath(program, dir))}");
        s.AppendLine();
        s.AppendLine("# 3. First login without Setup Assistant, and no idle lock: nobody sits at this session.");
        s.AppendLine("as_account /bin/mkdir -p \"$home/Library/Preferences/ByHost\"");
        s.AppendLine("sa=\"$home/Library/Preferences/com.apple.SetupAssistant.plist\"");
        s.AppendLine("as_account /usr/bin/touch \"$home/.skipbuddy\"");
        s.AppendLine("as_account /bin/sh -c '[ -f \"$1\" ] || /usr/bin/plutil -create xml1 \"$1\"' sh \"$sa\"");
        s.AppendLine("for key in DidSeeCloudSetupFinished DidSeePrivacySetup DidSeeSiriSetup DidScreenTimeSetup DidSeeTrueToneSetup \\");
        s.AppendLine("         DidSeeAppearanceSetup DidSeeTouchIDSetup DidSeeBiometricSetup DidSeeUnlockWithWatchSetup \\");
        s.AppendLine("         DidSeeiCloudStorageSetup DidSeeDefaultBrowserSetup DidSeeWelcome; do");
        s.AppendLine("  as_account /usr/bin/plutil -replace \"$key\" -bool YES \"$sa\"");
        s.AppendLine("done");
        s.AppendLine("uuid=$(/usr/sbin/ioreg -rd1 -c IOPlatformExpertDevice | /usr/bin/awk -F'\"' '/IOPlatformUUID/ {print $4}')");
        s.AppendLine("for f in \"$home/Library/Preferences/com.apple.screensaver.plist\" \"$home/Library/Preferences/ByHost/com.apple.screensaver.$uuid.plist\"; do");
        s.AppendLine("  as_account /bin/sh -c '[ -f \"$1\" ] || /usr/bin/plutil -create xml1 \"$1\"; /usr/bin/plutil -replace idleTime -integer 0 \"$1\"; /usr/bin/plutil -replace askForPassword -integer 0 \"$1\"' sh \"$f\"");
        s.AppendLine("done");
        s.AppendLine();
        s.AppendLine("# 4. The session launcher, the account's LaunchAgent: launchd loads it at the account's login.");
        s.AppendLine("as_account /bin/mkdir -p \"$home/.hpd-session\" \"$home/Library/LaunchAgents\"");
        s.AppendLine("as_account /bin/chmod 755 \"$home/.hpd-session\"");
        s.AppendLine($"as_account /usr/bin/tee \"$home/Library/LaunchAgents/{SessionLauncher.Label}.plist\" >/dev/null <<'HPD_PLIST'");
        s.Append(plist);
        s.AppendLine("HPD_PLIST");
        s.AppendLine("uid=$(/usr/bin/id -u \"$account\")");
        s.AppendLine("if /bin/launchctl print \"gui/$uid\" >/dev/null 2>&1; then");
        s.AppendLine($"  /bin/launchctl bootout \"gui/$uid/{SessionLauncher.Label}\" 2>/dev/null || true");
        s.AppendLine($"  /bin/launchctl bootstrap \"gui/$uid\" \"$home/Library/LaunchAgents/{SessionLauncher.Label}.plist\"");
        s.AppendLine("fi");
        s.AppendLine();
        s.AppendLine("# 5. Every other home closed to the account, for every process it runs: macOS homes are drwxr-x--- with");
        s.AppendLine("#    group staff, which every standard account is in.");
        s.AppendLine("for other in /Users/*; do");
        s.AppendLine("  name=$(/usr/bin/basename \"$other\")");
        s.AppendLine("  case \"$name\" in \"$account\"|Shared|Guest|.*) continue ;; esac");
        s.AppendLine("  [ -d \"$other\" ] && [ ! -L \"$other\" ] || continue");
        s.AppendLine($"  /bin/ls -led \"$other\" | /usr/bin/grep -q \"user:$account deny \" || /bin/chmod +a {Q(DenyEntry(a))} \"$other\"");
        s.AppendLine("done");
        if (options.AutoLogin)
        {
            s.AppendLine();
            s.AppendLine("# 6. Log the account in at every boot. FileVault refuses this.");
            if (options.Password is { } p)
                s.AppendLine($"/usr/sbin/sysadminctl -autologin set -userName \"$account\" -password {Q(p)} || echo 'auto-login was not set (FileVault?): log the account in after each restart'");
            else
                s.AppendLine("echo 'auto-login needs the account password (--password): not set'");
        }
        s.AppendLine();
        s.AppendLine("echo \"set up: $account\"");
        return s.ToString();
    }

    /// <summary>The script <c>hpd-session-launcher remove</c> runs as root: the launcher and the ACL entries go; the account only when asked.</summary>
    public static string RemoveScript(string account, bool deleteAccount)
    {
        Validate(new SessionAccountSetupOptions(account, 0, "x", []));
        var s = new StringBuilder();
        s.AppendLine("#!/bin/bash");
        s.AppendLine("set -uo pipefail");
        s.AppendLine($"account={Q(account)}; home=\"/Users/$account\"");
        s.AppendLine("uid=$(/usr/bin/id -u \"$account\" 2>/dev/null || true)");
        s.AppendLine($"[ -z \"$uid\" ] || /bin/launchctl bootout \"gui/$uid/{SessionLauncher.Label}\" 2>/dev/null || true");
        s.AppendLine($"[ -z \"$uid\" ] || /usr/bin/sudo -u \"$account\" -- /bin/rm -f \"$home/Library/LaunchAgents/{SessionLauncher.Label}.plist\" \"$home/.hpd-session/launcher.sock\"");
        s.AppendLine("for other in /Users/*; do");
        s.AppendLine($"  /bin/ls -led \"$other\" 2>/dev/null | /usr/bin/grep -q \"user:$account deny \" && /bin/chmod -a {Q(DenyEntry(account))} \"$other\"");
        s.AppendLine("done");
        if (deleteAccount)
            s.AppendLine("[ -z \"$uid\" ] || /usr/sbin/sysadminctl -deleteUser \"$account\"");
        s.AppendLine("echo \"removed: $account\"");
        return s.ToString();
    }

    /// <summary>The identifier a desktop program is signed with: fixed, since a permission grant names it.</summary>
    public static string SigningIdentifier(string program) => Path.GetFileName(program) switch
    {
        "hpd-computer-helper" => "dev.hpd.computer-helper",
        "hpd-session-launcher" => "dev.hpd.session-launcher",
        var name => "dev.hpd." + name,
    };

    /// <summary>
    /// codesign's arguments for a desktop program: its fixed identifier, the hardened runtime, and a secure
    /// timestamp for a Developer ID identity (the others cannot get one).
    /// </summary>
    public static IReadOnlyList<string> SignArguments(string program, string identity, string? keychain = null)
    {
        var args = new List<string> { "--force", "--sign", identity, "--identifier", SigningIdentifier(program), "--options", "runtime" };
        if (keychain is not null) { args.Add("--keychain"); args.Add(keychain); }
        args.Add(identity.StartsWith("Developer ID Application:", StringComparison.Ordinal) ? "--timestamp" : "--timestamp=none");
        args.Add(program);
        return args;
    }

    /// <summary>A generated password for a new account: 24 characters a person can type.</summary>
    public static string NewPassword()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKMNPQRSTUVWXYZ23456789";
        return string.Create(24, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++) span[i] = alphabet[System.Security.Cryptography.RandomNumberGenerator.GetInt32(alphabet.Length)];
        });
    }

    internal static string Q(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
