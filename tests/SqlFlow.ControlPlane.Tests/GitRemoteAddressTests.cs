using LibGit2Sharp;
using SqlFlow.SourceControl;
using Xunit;

namespace SqlFlow.ControlPlane.Tests;

/// <summary>
/// A git remote that names a folder on this machine is read as that folder, on every host, and a folder that is gone
/// fails before libgit2 is given the address, which would otherwise take a drive path for an ssh host.
/// </summary>
public sealed class GitRemoteAddressTests
{
    [Theory]
    [InlineData(@"C:\repos\estate", @"C:\repos\estate")]
    [InlineData("C:/repos/estate", "C:/repos/estate")]
    [InlineData(@"  d:\work\flows  ", @"d:\work\flows")]
    [InlineData(@"\\server\share\estate", @"\\server\share\estate")]
    [InlineData("/srv/repos/estate", "/srv/repos/estate")]
    public void A_drive_path_a_share_and_an_absolute_path_name_a_folder(string remote, string folder)
        => Assert.Equal(folder, GitRemoteAddress.LocalFolder(remote));

    [Theory]
    [InlineData("https://github.com/acme/flows.git")]
    [InlineData("http://git.example.com/flows.git")]
    [InlineData("ssh://git@github.com/acme/flows.git")]
    [InlineData("git@github.com:acme/flows.git")]
    [InlineData("server:repos/flows.git")]
    [InlineData("C:")]
    [InlineData("relative/flows")]
    [InlineData("")]
    public void Any_other_address_names_no_folder(string remote)
        => Assert.Null(GitRemoteAddress.LocalFolder(remote));

    [Fact]
    public void A_file_url_names_the_folder_it_points_at()
    {
        var folder = Path.Combine(Path.GetTempPath(), "sqlflow_remote_" + Guid.NewGuid().ToString("N"));
        Assert.Equal(folder, GitRemoteAddress.LocalFolder(new Uri(folder).AbsoluteUri));
    }

    [Fact]
    public void A_folder_that_is_gone_is_refused_saying_so()
    {
        var gone = Path.Combine(Path.GetTempPath(), "sqlflow_missing_" + Guid.NewGuid().ToString("N"));

        var ex = Assert.Throws<NotFoundException>(() => GitRemoteAddress.RequireLocalFolder(gone));

        Assert.Equal(
            $"the remote names the folder '{gone}', which does not exist on this host: it was moved or removed, or this host cannot see it.",
            ex.Message);
        Assert.Throws<NotFoundException>(() => GitRemoteAddress.RequireLocalFolder(new Uri(gone).AbsoluteUri));
    }

    [Fact]
    public void A_folder_that_exists_and_any_other_remote_pass()
    {
        var folder = Directory.CreateTempSubdirectory("sqlflow_remote_").FullName;
        try
        {
            GitRemoteAddress.RequireLocalFolder(folder);
            GitRemoteAddress.RequireLocalFolder(new Uri(folder).AbsoluteUri);
            GitRemoteAddress.RequireLocalFolder("https://github.com/acme/flows.git");
            GitRemoteAddress.RequireLocalFolder("git@github.com:acme/flows.git");
        }
        finally
        {
            Directory.Delete(folder);
        }
    }
}
