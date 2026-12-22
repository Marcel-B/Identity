using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Identity.Server.Data;
using Identity.Server.Options;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Identity.Server.Api;

/// <summary>
/// Lists clients and creates new ones, for agents that go through the vault (ADR-0022 of the platform). A person
/// approves every request there, so this API creates exactly what the request says or refuses it. It deliberately
/// cannot change or delete anything: whoever may do that could point an existing client at another address.
/// </summary>
public static partial class ClientApi
{
    public const string Path = "/api/admin/clients";
    public const string KeyHeader = "X-Api-Key";

    private const string KeyScheme = "ApiKey";
    private const string CreatedByProperty = "created_by";
    private const string CreatedByValue = "client-api";
    private const int MaxBodySize = 16 * 1024;

    /// <summary>
    /// Strict on purpose: an unknown, repeated or differently spelled property is an error. Otherwise the person could
    /// approve something that is then silently ignored or overridden.
    /// </summary>
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    [Description("Ein neuer öffentlicher Client: Authorization Code mit PKCE, ohne Secret, mit Zustimmung im Browser.")]
    public sealed record NewClient(
        [property: Description("Client-ID, z.B. „pi“. Darf noch nicht vergeben sein, auch nicht in anderer Groß- und Kleinschreibung.")]
        string ClientId,
        [property: Description("Name, den Benutzer bei der Zustimmung sehen.")]
        string DisplayName,
        [property: Description("Nur auf dem eigenen Rechner, mit festem Port, z.B. „http://127.0.0.1:8766/callback“.")]
        IReadOnlyList<string> RedirectUris,
        [property: Description("API-Scopes, die es schon gibt. openid, profile, email und roles darf jeder Client anfragen.")]
        IReadOnlyList<string> Scopes,
        [property: Description("Ob der Client Refresh Tokens bekommt.")]
        bool RefreshToken);

    public sealed record ClientInfo(
        string ClientId,
        string? DisplayName,
        string? Type,
        string? Consent,
        IReadOnlyList<string> GrantTypes,
        IReadOnlyList<string> RedirectUris,
        IReadOnlyList<string> Scopes,
        [property: Description("Ob der Client über diese API entstanden ist.")]
        bool CreatedByApi);

    /// <summary>The decoded hash, or null when the API is switched off. A hash that cannot be right stops the server.</summary>
    public static byte[]? KeyHash(ClientApiOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.KeyHash))
        {
            return null;
        }

        var text = options.KeyHash.Trim();
        return text.Length == 2 * SHA256.HashSizeInBytes && text.All(char.IsAsciiHexDigit)
            ? Convert.FromHexString(text)
            : throw new InvalidOperationException("ClientApi:KeyHash must be the SHA-256 of the key, 64 hexadecimal digits.");
    }

    public static void AddClientApi(this IServiceCollection services) => services.AddOpenApi("v1", options =>
    {
        options.ShouldInclude = description => description.RelativePath?.Trim('/') == Path.Trim('/');
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "Identity: Clients";
            document.Components ??= new();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes[KeyScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Header,
                Name = KeyHeader,
            };
            document.Security = [new() { [new OpenApiSecuritySchemeReference(KeyScheme, document)] = [] }];
            return Task.CompletedTask;
        });
    });

    public static void MapClientApi(this WebApplication app, byte[] keyHash)
    {
        app.MapOpenApi("/openapi/{documentName}.json");

        var clients = app.MapGroup(Path).AddEndpointFilter(async (context, next) =>
            HasKey(context.HttpContext.Request, keyHash)
                ? await next(context)
                : TypedResults.Problem($"Der Key in {KeyHeader} fehlt oder ist falsch.", statusCode: StatusCodes.Status401Unauthorized));

        clients.MapGet("", ListAsync)
            .WithSummary("Alle Clients, ohne Geheimnisse")
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        clients.MapPost("", CreateAsync)
            .WithSummary("Legt einen neuen öffentlichen Client an")
            .Accepts<NewClient>("application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    /// <summary>Whether the client was created here; the admin pages show it.</summary>
    public static async Task<bool> IsCreatedByApiAsync(IOpenIddictApplicationManager applications, object application) =>
        (await applications.GetPropertiesAsync(application)).TryGetValue(CreatedByProperty, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() == CreatedByValue;

    private static bool HasKey(HttpRequest request, byte[] keyHash) =>
        request.Headers[KeyHeader] is [{ Length: > 0 } key] &&
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(key)), keyHash);

    private static async Task<Ok<List<ClientInfo>>> ListAsync(IOpenIddictApplicationManager applications)
    {
        var clients = new List<ClientInfo>();
        await foreach (var application in applications.ListAsync())
        {
            clients.Add(await InfoAsync(applications, application));
        }

        return TypedResults.Ok(clients.OrderBy(client => client.ClientId, StringComparer.Ordinal).ToList());
    }

    // The body is read here and not by parameter binding: that would run before the key is checked.
    private static async Task<Results<Created<ClientInfo>, ProblemHttpResult>> CreateAsync(
        HttpRequest request,
        IOpenIddictApplicationManager applications,
        IOpenIddictScopeManager scopes,
        ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        if (!request.HasJsonContentType() || request.ContentLength is null or > MaxBodySize)
        {
            return Invalid($"Erwartet wird JSON mit höchstens {MaxBodySize} Bytes und Content-Length.");
        }

        NewClient? client;
        try
        {
            client = await JsonSerializer.DeserializeAsync<NewClient>(request.Body, Json, cancellationToken);
        }
        catch (JsonException exception)
        {
            return Invalid($"Unlesbar oder unbekanntes, doppeltes oder fehlendes Feld: {exception.Message}");
        }

        if (client is null)
        {
            return Invalid("Der Rumpf ist leer.");
        }

        if (await ErrorAsync(client, scopes, cancellationToken) is { } error)
        {
            return Invalid(error);
        }

        // Also in another spelling: "Portal-Host" next to "portal-host" would only serve to confuse.
        await foreach (var existing in applications.ListAsync(cancellationToken: cancellationToken))
        {
            if (string.Equals(await applications.GetClientIdAsync(existing, cancellationToken), client.ClientId, StringComparison.OrdinalIgnoreCase))
            {
                return Taken();
            }
        }

        string[] grants = client.RefreshToken ? [GrantTypes.AuthorizationCode, GrantTypes.RefreshToken] : [GrantTypes.AuthorizationCode];

        // Explicit consent: a client slipped in here must not get tokens unnoticed through an existing sign-in.
        var descriptor = ClientDescriptors.Create(client.ClientId, clientSecret: null, client.DisplayName,
            ConsentTypes.Explicit, grants, client.RedirectUris, postLogoutRedirectUris: [], client.Scopes);
        descriptor.Properties[CreatedByProperty] = JsonSerializer.SerializeToElement(CreatedByValue);

        object application;
        try
        {
            application = await applications.CreateAsync(descriptor, cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Two requests at once: the unique index decides.
            return Taken();
        }
        catch (OpenIddictExceptions.ValidationException exception)
        {
            return Invalid(exception.Message);
        }

        loggers.CreateLogger(typeof(ClientApi)).LogInformation(
            "Client {ClientId} created through the client API: redirect URIs {RedirectUris}, scopes {Scopes}, refresh token {RefreshToken}",
            client.ClientId, string.Join(' ', client.RedirectUris), string.Join(' ', client.Scopes), client.RefreshToken);

        return TypedResults.Created((string?)null, await InfoAsync(applications, application));
    }

    private static ProblemHttpResult Invalid(string detail) =>
        TypedResults.Problem(detail, statusCode: StatusCodes.Status400BadRequest);

    private static ProblemHttpResult Taken() =>
        TypedResults.Problem("Diese Client-ID gibt es schon. Ändern geht nur auf den Admin-Seiten.", statusCode: StatusCodes.Status409Conflict);

    private static async Task<string?> ErrorAsync(NewClient client, IOpenIddictScopeManager scopes, CancellationToken cancellationToken)
    {
        if (!ClientIdRegex().IsMatch(client.ClientId))
        {
            return "clientId: höchstens 100 Buchstaben, Ziffern, Punkte, Binde- und Unterstriche, vorne ein Buchstabe oder eine Ziffer.";
        }

        if (!DisplayNameRegex().IsMatch(client.DisplayName) || client.DisplayName != client.DisplayName.Trim())
        {
            return "displayName: 1 bis 100 sichtbare Zeichen, ohne Leerzeichen am Rand.";
        }

        if (client.RedirectUris.Count is 0 or > 10 || HasDuplicates(client.RedirectUris))
        {
            return "redirectUris: 1 bis 10 verschiedene Adressen.";
        }

        // Not FirstOrDefault: null can be an element of the list and must not count as "none found".
        var foreign = client.RedirectUris.Where(uri => !IsLoopback(uri)).ToList();
        if (foreign.Count > 0)
        {
            return $"redirectUris: „{foreign[0]}“ geht nicht. Erlaubt ist nur http auf 127.0.0.1, [::1] oder localhost mit festem Port, ohne Query, Fragment und Platzhalter.";
        }

        if (HasDuplicates(client.Scopes))
        {
            return "scopes: jeder Scope nur einmal.";
        }

        foreach (var scope in client.Scopes)
        {
            if (string.IsNullOrWhiteSpace(scope) || await scopes.FindByNameAsync(scope, cancellationToken) is null)
            {
                return $"scopes: Den API-Scope „{scope}“ gibt es nicht.";
            }
        }

        return null;
    }

    private static bool HasDuplicates(IReadOnlyList<string> values) => values.Distinct(StringComparer.Ordinal).Count() != values.Count;

    /// <summary>
    /// Compares with the normalised form, so the address shown to the person is the one that is stored:
    /// no user info, no other spelling of the host, no "..".
    /// </summary>
    private static bool IsLoopback(string? value) =>
        value is not null &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttp &&
        uri.Host is "127.0.0.1" or "[::1]" or "localhost" &&
        !uri.IsDefaultPort && uri.Port > 0 &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        !value.Contains('*', StringComparison.Ordinal) &&
        uri.AbsoluteUri == value;

    private static async Task<ClientInfo> InfoAsync(IOpenIddictApplicationManager applications, object application)
    {
        var permissions = await applications.GetPermissionsAsync(application);
        return new ClientInfo(
            (await applications.GetClientIdAsync(application))!,
            await applications.GetDisplayNameAsync(application),
            await applications.GetClientTypeAsync(application),
            await applications.GetConsentTypeAsync(application),
            With(Permissions.Prefixes.GrantType),
            [.. await applications.GetRedirectUrisAsync(application)],
            With(Permissions.Prefixes.Scope),
            await IsCreatedByApiAsync(applications, application));

        List<string> With(string prefix) =>
            [.. permissions.Where(permission => permission.StartsWith(prefix, StringComparison.Ordinal)).Select(permission => permission[prefix.Length..])];
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z")]
    private static partial Regex ClientIdRegex();

    // No control, formatting (e.g. direction overrides) or line separator characters.
    [GeneratedRegex(@"\A[^\p{C}\p{Zl}\p{Zp}]{1,100}\z")]
    private static partial Regex DisplayNameRegex();
}
