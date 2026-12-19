using LibGit2Sharp;

namespace SqlFlow.SourceControl;

/// <summary>
/// Reads a git remote's address the way git does, so a folder on this machine is never handed to libgit2 as something
/// else. libgit2 opens an address as a local repository only when the folder is there; one it cannot open that holds a
/// colon before its first slash it takes for scp-style ssh. A drive path to a folder that was moved or removed
/// (<c>C:\repos\estate</c>) therefore becomes the ssh host <c>C</c>, and the <c>ssh</c> it starts waits on its console
/// for an answer nobody gives, so the operation never ends. Every git operation that reads or writes a remote checks the
/// address here first (<see cref="RequireLocalFolder"/>), and a missing folder fails at once, saying so.
/// </summary>
public static class GitRemoteAddress
{
    /// <summary>
    /// The folder <paramref name="remote"/> names on this machine, or null when it names something else (an https, ssh
    /// or scp-style address). A folder is named by a drive path (<c>C:\repos\estate</c> or <c>C:/repos/estate</c>), a UNC
    /// share (<c>\\server\share\estate</c>), an absolute POSIX path (<c>/srv/repos/estate</c>), or a <c>file://</c> URL.
    /// A drive path is a folder on every host, as git reads it on Windows: as an scp-style address it would name a
    /// one-letter host.
    /// </summary>
    public static string? LocalFolder(string remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        var address = remote.Trim();
        if (address.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : null;
        }

        var drivePath = address.Length >= 3 && char.IsAsciiLetter(address[0]) && address[1] == ':' && address[2] is '\\' or '/';
        return drivePath || address.StartsWith('/') || address.StartsWith(@"\\", StringComparison.Ordinal) ? address : null;
    }

    /// <summary>
    /// Throws when <paramref name="remote"/> names a folder on this machine (<see cref="LocalFolder"/>) that does not
    /// exist, before libgit2 is given the address; does nothing for a folder that exists or for any other remote.
    /// </summary>
    /// <exception cref="NotFoundException">The remote names a folder this host does not have. It is libgit2's own
    /// exception, so every caller reports it with the context it gives any other failure to reach a remote.</exception>
    public static void RequireLocalFolder(string remote)
    {
        if (LocalFolder(remote) is { } folder && !Directory.Exists(folder))
        {
            throw new NotFoundException(
                $"the remote names the folder '{folder}', which does not exist on this host: it was moved or removed, or this host cannot see it.");
        }
    }
}
