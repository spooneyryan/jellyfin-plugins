using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Kit.Api;
using Jellyfin.Plugin.Kit.TestSupport.Web;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Jellyfin.Plugin.Kit.Tests.Api;

/// <summary>
/// <see cref="RawBodyAttribute"/> behind the harness's copy of Jellyfin's MVC: an action that reads
/// <c>Request.Body</c> itself and takes its options from the query string gets a body sent as a form as the bytes it
/// is. The same action without the attribute shows what MVC does on its own: a 400 for a form-encoded export, an
/// empty body for a multipart one.
/// </summary>
public sealed class RawBodyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> FormTypes => new()
    {
        "application/x-www-form-urlencoded",
        "multipart/form-data; boundary=zz"
    };

    [Theory]
    [MemberData(nameof(FormTypes))]
    [InlineData("application/json")]
    [InlineData("application/octet-stream")]
    public async Task WithTheAttribute_ABodyOfAnyContentType_ReachesTheActionAsItWasSent_AndTheQueryStillBinds(string contentType)
    {
        await using var host = await StartAsync();
        var body = Body(contentType);

        var (status, text) = await PostAsync(host, "/Fx/RawBody/Raw?mode=Replace&dryRun=false", body, contentType);

        Assert.True(status == HttpStatusCode.OK, $"{contentType}: {status} {text}");
        Assert.Equal("Replace|False|" + body, text);
    }

    [Fact]
    public async Task WithoutTheAttribute_AFormEncodedExport_IsMvcsOwn400_BeforeTheAction()
    {
        // The whole export is one form key, over the form reader's 2 KiB key limit.
        await using var host = await StartAsync();

        var (status, text) = await PostAsync(host, "/Fx/RawBody/Plain?mode=Replace", Body("application/x-www-form-urlencoded"), "application/x-www-form-urlencoded");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.DoesNotContain("Replace|", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutTheAttribute_AMultipartExport_IsReadIntoAForm_AndTheActionFindsAnEmptyBody()
    {
        await using var host = await StartAsync();

        var (status, text) = await PostAsync(host, "/Fx/RawBody/Plain?mode=Replace", Body("multipart/form-data; boundary=zz"), "multipart/form-data; boundary=zz");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Replace|null|", text);
    }

    [Fact]
    public async Task WithoutTheAttribute_AJsonBody_ReachesTheAction()
    {
        await using var host = await StartAsync();
        var body = Body("application/json");

        var (status, text) = await PostAsync(host, "/Fx/RawBody/Plain", body, "application/json");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("null|null|" + body, text);
    }

    // An export far over the form reader's 2 KiB key limit; as multipart, a body that parses as a form with one file.
    private static string Body(string contentType)
    {
        var json = "{\"Format\":\"jellyfin-plugin-export/1\",\"Padding\":\"" + new string('x', 10_000) + "\"}";
        return contentType.StartsWith("multipart", StringComparison.Ordinal)
            ? "--zz\r\nContent-Disposition: form-data; name=\"file\"; filename=\"export.json\"\r\nContent-Type: application/json\r\n\r\n" + json + "\r\n--zz--\r\n"
            : json;
    }

    private static Task<WebHostHarness> StartAsync() => new WebHostHarness().WithMvc(typeof(FxRawBodyController)).StartAsync();

    private static async Task<(HttpStatusCode Status, string Body)> PostAsync(WebHostHarness host, string path, string body, string contentType)
    {
        using var response = await host.SendAsync(HttpMethod.Post, path, request =>
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        });
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>An import-shaped action, with and without the attribute: options from the query, the body read by hand.</summary>
    [ApiController]
    [Route("Fx/RawBody")]
    public sealed class FxRawBodyController : ControllerBase
    {
        [HttpPost("Raw")]
        [RawBody]
        public Task<ActionResult<string>> PostFxRaw([FromQuery] string? mode, [FromQuery] bool? dryRun) => EchoAsync(mode, dryRun);

        [HttpPost("Plain")]
        public Task<ActionResult<string>> PostFxPlain([FromQuery] string? mode, [FromQuery] bool? dryRun) => EchoAsync(mode, dryRun);

        private async Task<ActionResult<string>> EchoAsync(string? mode, bool? dryRun)
        {
            using var reader = new StreamReader(Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(HttpContext.RequestAborted).ConfigureAwait(false);
            return $"{mode ?? "null"}|{(dryRun is null ? "null" : dryRun.Value.ToString())}|{body}";
        }
    }
}
