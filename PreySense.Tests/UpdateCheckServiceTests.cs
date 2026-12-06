using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using PreySense.Frontend.Services;

namespace PreySense.Tests;

[TestClass]
public sealed class UpdateCheckServiceTests
{
    private const string Digest = "2fcf524a823208c0432c7a33702a1eac4fa5b803bb4f8342a8bd59e378160756";

    private static string ReleaseJson(string assetUrl = "https://github.com/kaiizu/PreySense/releases/download/v3.1.8/PreySense.exe",
        string digest = "sha256:" + Digest, string assetName = "PreySense.exe") => $$"""
        {
          "tag_name": "v3.1.8",
          "html_url": "https://github.com/kaiizu/PreySense/releases/tag/v3.1.8",
          "assets": [
            { "name": "notes.txt", "size": 10, "browser_download_url": "https://github.com/x/notes.txt" },
            { "name": "{{assetName}}", "size": 2986491, "digest": "{{digest}}", "browser_download_url": "{{assetUrl}}" }
          ]
        }
        """;

    [TestMethod]
    public void ParseReleaseReadsTheExecutableAssetAndItsChecksum()
    {
        var release = UpdateCheckService.ParseRelease(ReleaseJson())!;
        Assert.AreEqual(new Version(3, 1, 8), release.Version);
        Assert.AreEqual("v3.1.8", release.Tag);
        Assert.AreEqual("https://github.com/kaiizu/PreySense/releases/tag/v3.1.8", release.PageUrl);
        Assert.AreEqual("https://github.com/kaiizu/PreySense/releases/download/v3.1.8/PreySense.exe", release.AssetUrl!.AbsoluteUri);
        Assert.AreEqual(2986491, release.AssetSize);
        Assert.AreEqual(Digest, release.Sha256);
    }

    [TestMethod]
    public void ParseReleaseRejectsDownloadsOutsideGitHubAndBadDigests()
    {
        Assert.IsNull(UpdateCheckService.ParseRelease(ReleaseJson(assetUrl: "https://evil.example/PreySense.exe"))!.AssetUrl);
        Assert.IsNull(UpdateCheckService.ParseRelease(ReleaseJson(assetUrl: "http://github.com/PreySense.exe"))!.AssetUrl);
        Assert.IsNull(UpdateCheckService.ParseRelease(ReleaseJson(digest: "sha1:abc"))!.Sha256);
        Assert.IsNull(UpdateCheckService.ParseRelease(ReleaseJson(assetName: "Other.exe"))!.AssetUrl);
        Assert.IsNull(UpdateCheckService.ParseRelease("""{ "tag_name": "nightly" }"""));
    }

    [TestMethod]
    public void VerifyDownloadChecksSizeExecutableHeaderAndSha256()
    {
        byte[] exe = [(byte)'M', (byte)'Z', 1, 2, 3];
        string sha = Convert.ToHexString(SHA256.HashData(exe)).ToLowerInvariant();
        UpdateCheckService.VerifyDownload(exe, exe.Length, sha);

        Assert.ThrowsExactly<InvalidDataException>(() => UpdateCheckService.VerifyDownload(exe, exe.Length + 1, sha));
        Assert.ThrowsExactly<InvalidDataException>(() => UpdateCheckService.VerifyDownload(exe, exe.Length, Digest));
        byte[] notExe = [1, 2, 3];
        Assert.ThrowsExactly<InvalidDataException>(() => UpdateCheckService.VerifyDownload(notExe, notExe.Length,
            Convert.ToHexString(SHA256.HashData(notExe)).ToLowerInvariant()));
    }

    [TestMethod]
    public void ApplyStagedUpdateSwapsExecutablesAndStartsTheNewOne()
    {
        string dir = Directory.CreateTempSubdirectory("PreySenseUpdate").FullName;
        try
        {
            string exe = Path.Combine(dir, "PreySense.exe"), staged = Path.Combine(dir, "PreySense.update.exe"), old = Path.Combine(dir, "PreySense.old.exe");
            File.WriteAllText(exe, "old");
            File.WriteAllText(staged, "new");
            File.WriteAllText(old, "stale");
            string[]? startedArgs = null;

            UpdateCheckService.ApplyStagedUpdate(exe, staged, old);
            UpdateCheckService.StartUpdated(exe, staged, old, 4242, (path, args) =>
            {
                Assert.AreEqual(exe, path);
                startedArgs = args;
            });

            Assert.AreEqual("new", File.ReadAllText(exe));
            Assert.AreEqual("old", File.ReadAllText(old));
            Assert.IsFalse(File.Exists(staged));
            CollectionAssert.AreEqual(new[] { "--after-update", "4242" }, startedArgs);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ApplyStagedUpdatePreservesPermissionsDuringSwapAndRollback(bool protectFromInheritance)
    {
        string dir = Directory.CreateTempSubdirectory("PreySenseUpdate").FullName;
        try
        {
            string exe = Path.Combine(dir, "PreySense.exe"), staged = Path.Combine(dir, "PreySense.update.exe"), old = Path.Combine(dir, "PreySense.old.exe");
            File.WriteAllText(exe, "old");
            File.WriteAllText(staged, "new");

            const AccessControlSections access = AccessControlSections.Access;
            var originalFile = new FileInfo(exe);
            var original = originalFile.GetAccessControl(access);
            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            original.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));
            if (protectFromInheritance) original.SetAccessRuleProtection(true, preserveInheritance: true);
            originalFile.SetAccessControl(original);
            string expected = originalFile.GetAccessControl(access).GetSecurityDescriptorSddlForm(access);

            UpdateCheckService.ApplyStagedUpdate(exe, staged, old);
            Assert.AreEqual(expected, originalFile.GetAccessControl(access).GetSecurityDescriptorSddlForm(access));
            Assert.ThrowsExactly<InvalidOperationException>(() =>
                UpdateCheckService.StartUpdated(exe, staged, old, 1, (_, _) => throw new InvalidOperationException("no start")));

            Assert.AreEqual("old", File.ReadAllText(exe));
            Assert.AreEqual(expected, originalFile.GetAccessControl(access).GetSecurityDescriptorSddlForm(access));
            Assert.IsFalse(File.Exists(old));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [TestMethod]
    public void ABlockedUpdateRestartsThePreviousVersionAndExplainsWhy()
    {
        string? started = null;
        string[]? startedArgs = null;
        UpdateCheckService.RestartPreviousAfterFailedUpdate(@"C:\Tools\PreySense\PreySense.exe", 4242,
            (path, args) => { started = path; startedArgs = args; });
        Assert.AreEqual(@"C:\Tools\PreySense\PreySense.exe", started);
        CollectionAssert.AreEqual(new[] { UpdateCheckService.AfterUpdateArgument, "4242", UpdateCheckService.UpdateBlockedArgument }, startedArgs);

        UpdateCheckService.CompletePendingUpdate(startedArgs!);
        Assert.IsTrue(UpdateCheckService.TakeBlockedUpdateNotice());
        Assert.IsFalse(UpdateCheckService.TakeBlockedUpdateNotice(), "The notice is shown once.");

        UpdateCheckService.CompletePendingUpdate([UpdateCheckService.AfterUpdateArgument, "4242"]);
        Assert.IsFalse(UpdateCheckService.TakeBlockedUpdateNotice());
    }
}
