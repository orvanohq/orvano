using System.Formats.Tar;
using Orvano.Infrastructure.Archives;
using Orvano.Modules.Functions;
using Orvano.Modules.Functions.Builds;
using Orvano.Modules.Functions.Functions;
using Orvano.Modules.Functions.Invocations;
using Orvano.Modules.Functions.Secrets;
using Orvano.Wire.Ids;
using Orvano.Wire.Sandbox;

namespace Orvano.UnitTests.Functions;

/// <summary>Spec 0060: secret names and values, the invocation plan, and the inline deploy's tar.</summary>
public sealed class DeploymentUnitTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("STRIPE_KEY", true)]
    [InlineData("_x", true)]
    [InlineData("a1", true)]
    [InlineData("1a", false)]
    [InlineData("has-dash", false)]
    [InlineData("has space", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("é", false)]
    public void A_secret_name_matches_the_environment_variable_rule(string? name, bool valid) => Assert.Equal(valid, SecretName.IsValid(name));

    [Fact]
    public void A_secret_name_is_at_most_128_characters() =>
        Assert.Equal((true, false), (SecretName.IsValid(new string('A', 128)), SecretName.IsValid(new string('A', 129))));

    [Theory]
    [InlineData("PATH")]
    [InlineData("path")]
    [InlineData("PORT")]
    [InlineData("HOME")]
    [InlineData("HTTP_PROXY")]
    [InlineData("no_proxy")]
    [InlineData("ORVANO_SANDBOX")]
    [InlineData("ORVANO_ANYTHING")]
    [InlineData("Orvano_mixed")]
    public void Names_the_sandbox_sets_and_every_orvano_name_are_reserved(string name) => Assert.True(SecretName.IsReserved(name));

    [Fact]
    public void An_ordinary_name_is_not_reserved() => Assert.False(SecretName.IsReserved("STRIPE_KEY"));

    [Fact]
    public void A_value_is_1_to_32768_utf8_bytes_with_no_nul()
    {
        Assert.Equal(1, SecretName.ValueBytes("x"));
        Assert.Equal(2, SecretName.ValueBytes("é"));
        Assert.Equal(32_768, SecretName.ValueBytes(new string('v', 32_768)));
        Assert.Null(SecretName.ValueBytes(new string('v', 32_769)));
        Assert.Null(SecretName.ValueBytes(new string('é', 16_385)));
        Assert.Null(SecretName.ValueBytes(""));
        Assert.Null(SecretName.ValueBytes(null));
        Assert.Null(SecretName.ValueBytes("a\0b"));
        Assert.Null(SecretName.ValueBytes("\ud800"));
    }

    [Fact]
    public void Limits_are_lowered_to_the_instance_maximum_and_never_raised()
    {
        var runs = new RunOptions { MaxMemoryMb = 512, MaxConcurrency = 3, MaxTimeout = TimeSpan.FromSeconds(10) };
        Assert.Equal(new RunLimits(10_000, 512, 3), InvocationPlan.Effective(new RunLimits(20_000, 1024, 10), runs));
        Assert.Equal(new RunLimits(5_000, 128, 1), InvocationPlan.Effective(new RunLimits(5_000, 128, 1), runs));
    }

    [Fact]
    public void The_request_carries_the_deployment_as_its_key_the_cpus_and_the_secrets_and_prints_redacted()
    {
        var project = ProjectId.New();
        var target = new InvocationTarget(FunctionId.New(), new RunLimits(15_000, 256, 5), DeploymentId.New(), BuildId.New(), "sha256:image");
        var request = InvocationPlan.Build(project, target, new Dictionary<string, string> { ["KEY"] = "planted-value" }, new RunOptions { Cpus = 0.5 },
            new SandboxHttpRequest("POST", "/", null, null, Convert.ToBase64String("planted-body"u8)));

        Assert.Equal((project.ToString(), "sha256:image", target.DeploymentId.ToString()), (request.ProjectId, request.ImageId, request.Key));
        Assert.Equal(new SandboxLimits(256, 0.5, 15_000, 5), request.Limits);
        Assert.Equal("planted-value", request.Env!["KEY"]);
        Assert.DoesNotContain("planted", request.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Convert.ToBase64String("planted-body"u8), request.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sandbox.busy", FunctionInvokeFailure.Busy)]
    [InlineData("sandbox.docker_unavailable", FunctionInvokeFailure.ExecutorUnavailable)]
    [InlineData("sandbox.docker_too_old", FunctionInvokeFailure.ExecutorUnavailable)]
    [InlineData("sandbox.runtime_unavailable", FunctionInvokeFailure.ExecutorUnavailable)]
    [InlineData("sandbox.image_not_found", FunctionInvokeFailure.Internal)]
    [InlineData(null, FunctionInvokeFailure.Internal)]
    internal void An_executor_problem_maps_to_one_failure(string? code, FunctionInvokeFailure failure) => Assert.Equal(failure, InvocationPlan.FromProblem(code));

    [Fact]
    public void Failures_and_outcomes_have_their_wire_names()
    {
        Assert.Equal(["not_found", "not_deployed", "secrets_unavailable", "busy", "executor_unavailable", "internal"],
            Enum.GetValues<FunctionInvokeFailure>().Select(InvocationPlan.Name));
        Assert.Equal(["ok", "timeout", "out_of_memory", "crashed", "start_failed", "response_too_large"], Enum.GetValues<SandboxOutcome>().Select(InvocationPlan.Name));
    }

    [Theory]
    [InlineData("/abs.js")]
    [InlineData("../up.js")]
    [InlineData("a/../b.js")]
    [InlineData("./a.js")]
    [InlineData("a//b.js")]
    [InlineData("dir/")]
    [InlineData("back\\slash.js")]
    [InlineData("")]
    [InlineData(null)]
    public void A_bad_inline_path_is_refused_by_position_only(string? path)
    {
        var refused = Assert.Throws<SourceRefusedException>(() => InlineSource.Decode(3, path, "planted", null, false));
        Assert.StartsWith("files[3].path", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("planted", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Inline_content_is_utf8_or_base64()
    {
        Assert.Equal("hi"u8.ToArray(), InlineSource.Decode(0, "a.js", "hi", null, false).Content);
        Assert.Equal("hi"u8.ToArray(), InlineSource.Decode(0, "a.js", "aGk=", "base64", false).Content);
        Assert.Contains("base64", Assert.Throws<SourceRefusedException>(() => InlineSource.Decode(1, "a.js", "not base64!", "base64", false)).Message, StringComparison.Ordinal);
        Assert.Contains("encoding", Assert.Throws<SourceRefusedException>(() => InlineSource.Decode(1, "a.js", "x", "hex", false)).Message, StringComparison.Ordinal);
        Assert.Contains("content", Assert.Throws<SourceRefusedException>(() => InlineSource.Decode(1, "a.js", null, null, false)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_tar_holds_each_file_once_with_its_folders_fixed_modes_and_the_epoch()
    {
        using var output = new MemoryStream();
        var packed = await InlineSource.PackAsync(
            [InlineSource.Decode(0, "index.js", "one", null, false), InlineSource.Decode(1, "lib/run.sh", "two", null, true)], output, 1024 * 1024, 100, Cancel);

        Assert.Equal(SourceFormat.Inline, packed.Format);
        Assert.Equal(3, packed.Entries);
        Assert.Equal(output.Length, packed.Bytes);
        output.Position = 0;
        using var reader = new TarReader(output);
        var entries = new List<(string, TarEntryType, UnixFileMode, DateTimeOffset)>();
        while (reader.GetNextEntry() is { } entry)
        {
            entries.Add((entry.Name, entry.EntryType, entry.Mode, entry.ModificationTime));
        }

        const UnixFileMode Rwx = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        const UnixFileMode Rw = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        Assert.Equal(
            [("index.js", TarEntryType.RegularFile, Rw, DateTimeOffset.UnixEpoch), ("lib/", TarEntryType.Directory, Rwx, DateTimeOffset.UnixEpoch),
             ("lib/run.sh", TarEntryType.RegularFile, Rwx, DateTimeOffset.UnixEpoch)], entries);
    }

    [Fact]
    public async Task The_same_files_pack_to_the_same_bytes()
    {
        async Task<string> HashAsync()
        {
            using var output = new MemoryStream();
            return (await InlineSource.PackAsync([InlineSource.Decode(0, "a/b.js", "x", null, false)], output, 1024 * 1024, 100, Cancel)).Sha256;
        }

        Assert.Equal(await HashAsync(), await HashAsync());
    }

    [Theory]
    [InlineData("a.js", "a.js")]
    [InlineData("a", "a/b.js")]
    [InlineData("a/b.js", "a")]
    public async Task A_path_twice_or_both_file_and_folder_is_refused(string first, string second)
    {
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<SourceRefusedException>(() =>
            InlineSource.PackAsync([InlineSource.Decode(0, first, "x", null, false), InlineSource.Decode(1, second, "y", null, false)], output, 1024 * 1024, 100, Cancel));
    }

    [Fact]
    public async Task The_tar_counts_against_the_source_caps()
    {
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<SourceTooLargeException>(() =>
            InlineSource.PackAsync([new InlineFile("big.js", new byte[64 * 1024], false)], output, 32 * 1024, 100, Cancel));
        using var second = new MemoryStream();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            InlineSource.PackAsync([new InlineFile("a.js", [1], false), new InlineFile("b.js", [2], false)], second, 1024 * 1024, 1, Cancel));
    }

    [Fact]
    public void A_deployment_cap_and_the_inline_cap_are_checked_at_startup()
    {
        Assert.Equal(5 * 1024 * 1024, new BuildOptions().MaxInlineBytes);
        Assert.Equal(1000, new DeploymentOptions().MaxPerFunction);
        Assert.Equal(50, new SecretOptions().MaxPerProject);
        Assert.Equal(49_152, SecretOptions.MaxTotalBytes);
    }
}
