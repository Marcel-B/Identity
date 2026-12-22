using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Identity.Server.Api;
using Identity.Server.Options;
using Microsoft.AspNetCore.Hosting;

namespace Identity.Server.Tests;

public sealed class ClientApiTests(IdentityServerFactory factory) : IClassFixture<IdentityServerFactory>
{
    private const string Redirect = "http://127.0.0.1:8766/callback";

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("wrong")]
    [InlineData("TEST-CLIENT-API-KEY")]
    public async Task Without_the_key_nothing_is_answered(string? key)
    {
        var client = Api(key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(ClientApi.Path, Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, Body("no-key"))).StatusCode);

        // Checked before the body is read: no hints about its format without the key.
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(client, "{")).StatusCode);
        Assert.DoesNotContain(await ListAsync(), entry => entry.GetProperty("clientId").GetString() == "no-key");
    }

    [Fact]
    public async Task An_admin_session_does_not_replace_the_key()
    {
        var admin = factory.CreateBrowser();
        await admin.LoginAsync(IdentityServerFactory.AdminEmail, IdentityServerFactory.AdminPassword);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync(ClientApi.Path, Cancel)).StatusCode);
    }

    [Fact]
    public async Task Without_a_hash_the_api_does_not_exist()
    {
        await using var off = factory.WithWebHostBuilder(builder => builder.UseSetting("ClientApi:KeyHash", ""));
        var client = off.CreateClient();
        client.DefaultRequestHeaders.Add(ClientApi.KeyHeader, IdentityServerFactory.ClientApiKey);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(ClientApi.Path, Cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(client, Body("off"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/openapi/v1.json", Cancel)).StatusCode);
    }

    [Theory]
    [InlineData("test-client-api-key")]
    [InlineData("abcd")]
    public void A_key_instead_of_its_hash_stops_the_server(string value) =>
        Assert.Throws<InvalidOperationException>(() => ClientApi.KeyHash(new ClientApiOptions { KeyHash = value }));

    [Fact]
    public async Task Created_client_is_public_and_asks_for_consent()
    {
        var response = await PostAsync(Api(), Body("agent", redirect: Redirect));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);
        Assert.Equal("public", created.GetProperty("type").GetString());
        Assert.Equal("explicit", created.GetProperty("consent").GetString());
        Assert.True(created.GetProperty("createdByApi").GetBoolean());
        Assert.Equal(["authorization_code", "refresh_token"], Strings(created, "grantTypes").Order());

        // Without PKCE there is no code, not even a login.
        var browser = factory.CreateBrowser();
        var (verifier, challenge) = Browser.Pkce();
        var url = Browser.AuthorizeUrl("agent", Redirect, "openid offline_access demo-api", challenge);
        var withoutPkce = await browser.FollowAsync(await browser.GetAsync(
            url.Replace("code_challenge=" + challenge, "", StringComparison.Ordinal).Replace("code_challenge_method=S256", "", StringComparison.Ordinal), Cancel));
        Assert.DoesNotContain("code=", withoutPkce.Headers.Location?.Query ?? "");

        // Signed in already, and still asked.
        var page = await browser.FollowAsync(await browser.LoginAsync(IdentityServerFactory.AdminEmail, IdentityServerFactory.AdminPassword, url));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync(Cancel);
        Assert.Contains("Agent", html);
        Assert.Contains("submit.Accept", html);
        Assert.NotEmpty(verifier);
    }

    [Fact]
    public async Task Refresh_token_only_when_asked_for()
    {
        var response = await PostAsync(Api(), Body("no-refresh", refresh: "false"));
        var created = await response.Content.ReadFromJsonAsync<JsonElement>(Cancel);
        Assert.Equal(["authorization_code"], Strings(created, "grantTypes"));
    }

    [Theory]
    [InlineData("web")]
    [InlineData("WEB")]
    public async Task Existing_clients_stay_as_they_are(string clientId)
    {
        var before = (await ListAsync()).Single(entry => entry.GetProperty("clientId").GetString() == "web").GetRawText();
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(Api(), Body(clientId))).StatusCode);
        var after = (await ListAsync()).Single(entry => string.Equals(entry.GetProperty("clientId").GetString(), "web", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(before, after.GetRawText());
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Nothing_can_be_changed_or_deleted(string method)
    {
        foreach (var path in new[] { ClientApi.Path, ClientApi.Path + "/web" })
        {
            var response = await Api().SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = Json(Body("web")) }, Cancel);
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
        }
    }

    [Theory]
    [InlineData("https://evil.example/callback")]
    [InlineData("http://evil.example:8766/callback")]
    [InlineData("http://127.0.0.1/callback")]
    [InlineData("http://127.0.0.1:80/callback")]
    [InlineData("https://127.0.0.1:8766/callback")]
    [InlineData("http://127.0.0.1:8766@evil.example:80/")]
    [InlineData("http://user@127.0.0.1:8766/callback")]
    [InlineData("http://127.0.0.1.evil.example:8766/")]
    [InlineData("http://127.1:8766/callback")]
    [InlineData("http://LOCALHOST:8766/callback")]
    [InlineData("http://0.0.0.0:8766/callback")]
    [InlineData("http://localhost:*/callback")]
    [InlineData("http://localhost:8766/*")]
    [InlineData("http://localhost:8766/a/../b")]
    [InlineData("http://localhost:8766/callback?x=1")]
    [InlineData("http://localhost:8766/callback#x")]
    [InlineData(" http://localhost:8766/callback")]
    [InlineData("myapp://callback")]
    [InlineData("/callback")]
    [InlineData("")]
    public async Task Redirects_only_to_the_own_machine(string redirect) => await RefusedAsync(Body("refused", redirect: redirect));

    [Theory]
    [InlineData("http://127.0.0.1:1234/callback", "loopback-4")]
    [InlineData("http://[::1]:1234/callback", "loopback-6")]
    [InlineData("http://localhost:1234/", "loopback-name")]
    public async Task Loopback_addresses_are_stored_as_shown(string redirect, string clientId)
    {
        var response = await PostAsync(Api(), Body(clientId, redirect: redirect));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal([redirect], Strings(await response.Content.ReadFromJsonAsync<JsonElement>(Cancel), "redirectUris"));
    }

    [Theory]
    [InlineData("""{"clientId":"refused","displayName":"x","redirectUris":["http://localhost:1/"],"scopes":[],"refreshToken":true,"clientSecret":"s"}""")]
    [InlineData("""{"clientId":"refused","displayName":"x","redirectUris":["http://localhost:1/"],"scopes":[],"refreshToken":true,"consent":"implicit"}""")]
    [InlineData("""{"clientId":"shown","displayName":"x","redirectUris":["http://localhost:1/"],"scopes":[],"refreshToken":true,"clientId":"refused"}""")]
    [InlineData("""{"ClientId":"refused","displayName":"x","redirectUris":["http://localhost:1/"],"scopes":[],"refreshToken":true}""")]
    [InlineData("""{"clientId":"refused","displayName":"x","redirectUris":["http://localhost:1/"],"scopes":[]}""")]
    [InlineData("""{"clientId":"refused","displayName":null,"redirectUris":["http://localhost:1/"],"scopes":[],"refreshToken":true}""")]
    [InlineData("""{"clientId":"refused","displayName":"x","redirectUris":[null],"scopes":[],"refreshToken":true}""")]
    [InlineData("""{"clientId":"refused","displayName":"x","redirectUris":[],"scopes":[],"refreshToken":true}""")]
    [InlineData("""{"clientId":"refused","displayName":"x","redirectUris":["http://localhost:1/"],"scopes":[null],"refreshToken":true}""")]
    [InlineData("""{"clientId":"refused","displayName":"x","redirectUris":["http://localhost:1/"],"scopes":["missing-api"],"refreshToken":true}""")]
    [InlineData("""{"clientId":"refused","displayName":"x","redirectUris":["http://localhost:1/"],"scopes":["demo-api","demo-api"],"refreshToken":true}""")]
    [InlineData("""{"clientId":"refused\n","displayName":"x","redirectUris":["http://localhost:1/"],"scopes":[],"refreshToken":true}""")]
    [InlineData("""{"clientId":"refused","displayName":"x\u202ey","redirectUris":["http://localhost:1/"],"scopes":[],"refreshToken":true}""")]
    [InlineData("""{"clientId":"refused","displayName":" ","redirectUris":["http://localhost:1/"],"scopes":[],"refreshToken":true}""")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task What_is_not_exactly_right_is_refused(string body) => await RefusedAsync(body);

    [Fact]
    public async Task List_has_no_secrets_and_admin_pages_show_the_origin()
    {
        await PostAsync(Api(), Body("listed"));
        var text = await Api().GetStringAsync(ClientApi.Path, Cancel);
        Assert.Contains("\"web\"", text);
        Assert.DoesNotContain("secret", text, StringComparison.OrdinalIgnoreCase);

        var admin = factory.CreateBrowser();
        await admin.LoginAsync(IdentityServerFactory.AdminEmail, IdentityServerFactory.AdminPassword);
        var page = await admin.GetPageAsync("/Admin/Clients");
        Assert.Matches("(?s)>listed</a>(?:(?!</tr>).)*API \\(Vault\\)", page);
        Assert.Matches("(?s)>web</a>(?:(?!</tr>).)*Verwaltung", page);
    }

    [Fact]
    public async Task OpenApi_describes_only_this_api()
    {
        var document = await factory.CreateBrowser().GetFromJsonAsync<JsonElement>("/openapi/v1.json", Cancel);
        var path = Assert.Single(document.GetProperty("paths").EnumerateObject());
        Assert.Equal(ClientApi.Path, path.Name);
        Assert.Equal(["get", "post"], path.Value.EnumerateObject().Select(operation => operation.Name).Order());
        Assert.Equal(ClientApi.KeyHeader, document.GetProperty("components").GetProperty("securitySchemes").GetProperty("ApiKey").GetProperty("name").GetString());
    }

    private async Task RefusedAsync(string body)
    {
        var response = await PostAsync(Api(), body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain(await ListAsync(), entry => entry.GetProperty("clientId").GetString()!.Trim() is "refused" or "shown");
    }

    private HttpClient Api(string? key = IdentityServerFactory.ClientApiKey)
    {
        var client = factory.CreateBrowser();
        if (key is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(ClientApi.KeyHeader, key);
        }

        return client;
    }

    private async Task<List<JsonElement>> ListAsync() =>
        [.. (await Api().GetFromJsonAsync<JsonElement>(ClientApi.Path, Cancel)).EnumerateArray()];

    private static string Body(string clientId, string redirect = "http://localhost:4711/callback", string refresh = "true") =>
        $$"""{"clientId":"{{clientId}}","displayName":"Agent","redirectUris":["{{redirect}}"],"scopes":["demo-api"],"refreshToken":{{refresh}}}""";

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string body) => client.PostAsync(ClientApi.Path, Json(body), Cancel);

    private static IEnumerable<string> Strings(JsonElement element, string name) => element.GetProperty(name).EnumerateArray().Select(value => value.GetString()!);
}
