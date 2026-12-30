using Xunit;
using Xunit.Abstractions;

namespace BcDevEnv.Cli.IntegrationTests;

public sealed class ContainerInstallAppTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> MajorVersions =>
        IntegrationSettings.Majors.Select(major => new object[] { major });

    [IntegrationTheory]
    [MemberData(nameof(MajorVersions))]
    public async Task ArtifactContainsPlatformServiceAndManifest(int major)
    {
        var latest = PlatformIndex.LatestForMajor(await PlatformIndex.FetchAsync(), major);
        var artifact = await PlatformArtifact.EnsureAsync(latest.Raw, output.WriteLine);
        Assert.True(File.Exists(Path.Combine(artifact, "manifest.json")));
        Assert.NotEmpty(Directory.GetFiles(artifact, "Microsoft.Dynamics.Nav.Server.exe", SearchOption.AllDirectories));
    }

    [ContainerTheory]
    [MemberData(nameof(MajorVersions))]
    public async Task ImageContainerAndOptionalAppUsePublicCommandSurface(int major)
    {
        var latest = PlatformIndex.LatestForMajor(await PlatformIndex.FetchAsync(), major);
        var tag = $"bcdevenv-it:{latest.Raw}";
        var container = $"bcdevenv-it-{major}";
        var passwordVariable = $"BCDEVENV_IT_PASSWORD_{major}";
        Environment.SetEnvironmentVariable(passwordVariable, $"{Guid.NewGuid():N}!aA7");
        try
        {
            AssertSuccess(CliRunner.Run(TimeSpan.FromHours(2),
                "image", "build", "--version", latest.Raw, "--apps", "none", "--tag", tag));
            AssertSuccess(CliRunner.Run("container", "create", "--image", tag, "--name", container,
                "--auth", "UserPassword", "--password-env", passwordVariable));
            var testApp = Environment.GetEnvironmentVariable("BCDEVENV_TEST_APP");
            if (!string.IsNullOrWhiteSpace(testApp))
                AssertSuccess(CliRunner.Run("app", "publish", testApp, "--container", container,
                    "--password-env", passwordVariable));
        }
        finally
        {
            output.WriteLine(CliRunner.Run("container", "remove", container, "--force").Combined);
            output.WriteLine(CliRunner.Run("image", "remove", tag, "--force").Combined);
            Environment.SetEnvironmentVariable(passwordVariable, null);
        }
    }

    private void AssertSuccess(CliResult result)
    {
        output.WriteLine(result.Combined);
        Assert.True(result.Ok, $"CLI failed (exit {result.ExitCode}).{Environment.NewLine}{result.Combined}");
    }
}
