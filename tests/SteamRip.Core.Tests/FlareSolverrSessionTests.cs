using System.Net;
using System.Text;
using System.Text.Json;
using SteamRip.Core.Solver;

namespace SteamRip.Core.Tests;

public class FlareSolverrSessionTests
{
    private const string SolveOk =
        """{"status":"ok","message":"Challenge not detected!","solution":{"url":"https://steamrip.com/","status":200,"response":"<html></html>","userAgent":"ua","cookies":[]}}""";

    [Theory]
    [InlineData(
        """{"status":"ok","message":"Session created successfully.","session":"local.v1.b4db425c7b2140cfac25d51828d4e181","sessionCreated":true,"version":"3.10.1"}""",
        "local.v1.b4db425c7b2140cfac25d51828d4e181"
    )]
    [InlineData(
        """{"status":"ok","message":"Session created successfully.","session":"8d4c2a1e-6b90-4f3a-9c17-2e5b0a8d4f11","version":"3.3.21"}""",
        "8d4c2a1e-6b90-4f3a-9c17-2e5b0a8d4f11"
    )]
    public async Task Session_requests_use_the_id_returned_by_sessions_create(
        string createBody,
        string expectedId
    )
    {
        var stub = new SolverStub(createBody, SolveOk);
        var client = new FlareSolverrClient(new HttpClient(stub), () => "http://solver.test");

        await using var session = await client.CreateSessionAsync();
        await session.GetAsync("https://steamrip.com/");

        Assert.DoesNotContain("\"session\"", stub.Bodies[0]);
        using var get = JsonDocument.Parse(stub.Bodies[1]);
        Assert.Equal(expectedId, get.RootElement.GetProperty("session").GetString());
    }

    [Fact]
    public async Task CreateSession_throws_when_the_solver_rejects_the_request()
    {
        const string rejected =
            """{"status":"error","message":"Error: Invalid session ID 'sr-testdead'. Persistent session IDs must be canonical '<owner>.v1.<32 lowercase hex>' values returned by sessions.create."}""";
        var stub = new SolverStub(rejected, SolveOk);
        var client = new FlareSolverrClient(new HttpClient(stub), () => "http://solver.test");

        var ex = await Assert.ThrowsAsync<SolverException>(() => client.CreateSessionAsync());
        Assert.Contains("Invalid session ID", ex.Message);
    }

    private sealed class SolverStub(string createBody, string solveBody) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Bodies.Add(body);
            var cmd =
                body.Length == 0 ? "" : JsonElement.Parse(body).GetProperty("cmd").GetString();
            var payload = cmd == "sessions.create" ? createBody : solveBody;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
        }
    }
}
