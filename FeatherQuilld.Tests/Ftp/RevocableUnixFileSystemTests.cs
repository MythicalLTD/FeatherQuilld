using FeatherQuilld.Utils.Ftp;
using FeatherQuilld.Utils.WebSpaces;
using FubarDev.FtpServer.FileSystem.DotNet;

namespace FeatherQuilld.Tests.Ftp;

public class RevocableUnixFileSystemTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fq-ftp-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AccessChange_ClosesOffTheFiles(bool removed)
    {
        var access = new WebSpaceUserAccessService();
        var (user, space) = (Guid.NewGuid(), Guid.NewGuid());
        var fs = new RevocableUnixFileSystem(
            new DotNetFileSystem(_root, true), access.GetSessionToken(user.ToString(), space.ToString()));

        await fs.CreateDirectoryAsync(fs.Root, "before", CancellationToken.None);
        if (removed)
            access.Deauthorize(user, [space]);
        else
            access.SetPermissions(user, space, ["file.read"]);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => fs.CreateDirectoryAsync(fs.Root, "after", CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => fs.GetEntriesAsync(fs.Root, CancellationToken.None));
        Assert.True(Directory.Exists(Path.Combine(_root, "before")));
        Assert.False(Directory.Exists(Path.Combine(_root, "after")));
    }

    [Fact]
    public void SessionTokens_OnlyEndForTheAffectedUserAndWebSpace()
    {
        var access = new WebSpaceUserAccessService();
        var (user, space) = (Guid.NewGuid(), Guid.NewGuid());
        var affected = access.GetSessionToken(user, space);
        var otherUser = access.GetSessionToken(Guid.NewGuid(), space);
        var otherSpace = access.GetSessionToken(user, Guid.NewGuid());

        access.Deauthorize(user, [space]);

        Assert.True(affected.IsCancellationRequested);
        Assert.False(otherUser.IsCancellationRequested);
        Assert.False(otherSpace.IsCancellationRequested);
        Assert.False(access.GetSessionToken(user, space).IsCancellationRequested);
        Assert.False(access.GetSessionToken("sftp:extra", space.ToString()).CanBeCanceled);
    }
}
