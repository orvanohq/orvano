using System.Net;
using System.Text;
using Orvano.Executor.Docker;
using Orvano.Executor.Sandbox;

namespace Orvano.Executor.Tests.Unit;

/// <summary>
/// The image read behind <c>GET /v1/sandbox/images/{project_id}/{build_id}</c> (spec 0092, AC-18): the image name comes
/// from the executor's own naming, and only this instance's run image of that project counts.
/// </summary>
public sealed class ImageLookupTests
{
    private const string Project = "prj_01jd8yq2r3s4t5v6w7x8y9z0ab";

    private const string Build = "bld_01jd8yq2r3s4t5v6w7x8y9z0cd";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private sealed class DockerStub(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static string Image(string sandbox = "image", string instance = "unit", string project = Project, string volumes = "null") =>
        "{\"Id\":\"sha256:abc\",\"Config\":{\"Labels\":{\"orvano.sandbox\":\"" + sandbox + "\",\"orvano.instance\":\"" + instance
        + "\",\"orvano.project\":\"" + project + "\"},\"Volumes\":" + volumes + "}}";

    private static (ImageLookup Lookup, DockerStub Docker) Make(HttpStatusCode status, string body)
    {
        var docker = new DockerStub(status, body);
        var options = Settings.Options();
        var client = new DockerClient(new HttpClient(docker) { BaseAddress = new Uri("http://docker") }, options);
        return (new ImageLookup(client, new Naming(options)), docker);
    }

    [Fact]
    public async Task The_run_image_of_the_project_and_build_answers_its_id_and_is_named_by_the_executor()
    {
        var (lookup, docker) = Make(HttpStatusCode.OK, Image());

        Assert.Equal("sha256:abc", await lookup.FindAsync(Project, Build, Cancel));
        Assert.Equal($"GET /v1.44/images/orvano-sb-img/unit/{Project}:{Build}/json", Assert.Single(docker.Paths));
    }

    [Fact]
    public async Task A_missing_image_answers_null() =>
        Assert.Null(await Make(HttpStatusCode.NotFound, """{"message":"No such image"}""").Lookup.FindAsync(Project, Build, Cancel));

    [Theory]
    [InlineData("build", "unit", Project, "null")]
    [InlineData("image", "other", Project, "null")]
    [InlineData("image", "unit", "prj_01jd8yq2r3s4t5v6w7x8y9z0ef", "null")]
    [InlineData("image", "unit", Project, """{"/data":{}}""")]
    public async Task An_image_that_is_not_this_instances_run_image_of_the_project_answers_null(string sandbox, string instance, string project, string volumes) =>
        Assert.Null(await Make(HttpStatusCode.OK, Image(sandbox, instance, project, volumes)).Lookup.FindAsync(Project, Build, Cancel));

    [Fact]
    public async Task An_unlabeled_image_answers_null() =>
        Assert.Null(await Make(HttpStatusCode.OK, """{"Id":"sha256:abc","Config":{}}""").Lookup.FindAsync(Project, Build, Cancel));
}
