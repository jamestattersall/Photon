using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.OpenApi;
using Photon;
using Photon.Models;
using Serilog;
using System.Security.Claims;
using System.DirectoryServices.Protocols;
using System.Net;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Http.HttpResults;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddHttpContextAccessor();

builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Windows & Microsoft Account Auth API",
        Version = "v1",
        Description = "Use POST /login first to set the WinAuthSession cookie, then test protected endpoints."
    });
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "WinAuthSession";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

        // Automatically expire the server-side cookie after 5 minutes of API inactivity
        options.ExpireTimeSpan = TimeSpan.FromHours(1);
        options.SlidingExpiration = true;

        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });

// Admin page (/Admin endpoints): login adds the PhotonAdmin role to the cookie when the user holds
// one of AuthSettings:AdminRoles. The cookie scheme is named so the role is read from the cookie.
const string AdminRole = "PhotonAdmin";
// Changing patient values (/SaveRow, /DeleteRow): likewise PhotonEdit, for AuthSettings:EditRoles.
const string EditRole = "PhotonEdit";
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Admin", policy => policy
        .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireRole(AdminRole));
    options.AddPolicy("Edit", policy => policy
        .AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireRole(EditRole));
});
// No scheme argument: AddAuthentication(scheme) would replace the cookie as the default scheme,
// and the data endpoints' RequireAuthorization() would then authenticate with Negotiate.
builder.Services.AddAuthentication().AddNegotiate();

builder.Host.UseSerilog((context, configuration) =>
    configuration.ReadFrom.Configuration(context.Configuration));


var app = builder.Build();

app.UseHttpsRedirection();

// Under an IIS sub-application (PathBase /Photon), a request for /Photon without the trailing
// slash would get index.html from the fallback, and its relative links (main.js, BASE_URL)
// would then resolve against the site root and 404. Redirect it to /Photon/.
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (request.PathBase.HasValue)
    {
        var rawTarget = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()?.RawTarget ?? "";
        var rawPath = rawTarget.Split('?', 2)[0];
        if (!request.Path.HasValue || (request.Path == "/" && rawPath.Length > 0 && !rawPath.EndsWith('/')))
        {
            context.Response.Redirect($"{request.PathBase}/{request.QueryString}");
            return;
        }
    }
    await next();
});

app.UseFileServer();

app.UseSwagger();
app.UseSwaggerUI(options =>
{
    options.SwaggerEndpoint("./v1/swagger.json", "Windows Auth API v1");

    // Crucial: Ensure Swagger UI's fetch client includes HTTP-only cookies on every request
    options.UseRequestInterceptor("(req) => { req.credentials = 'include'; return req; }");
});


app.UseDefaultFiles();

app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.Append("Cache-Control", "no-cache, no-store, must-revalidate");
        ctx.Context.Response.Headers.Append("Pragma", "no-cache");
        ctx.Context.Response.Headers.Append("Expires", "0");
    }
});
app.MapFallbackToFile("index.html");

app.UseDeveloperExceptionPage();


app.UseAuthentication();
app.UseAuthorization();


// Fix for CS8604: Ensure connectionString is not null before using it
var connectionString = builder.Configuration.GetConnectionString("default");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Database connection string 'default' is missing or invalid.");
}

Photon.ProtonRepository repository = new(connectionString);
Photon.QuarkService quark = new(connectionString);
Photon.ValueEditor editor = new(connectionString);

// lookup picker: all of an attribute's lookups when there are few, otherwise the page searches
const int LookupPickerItems = 150;
app.MapGet("/LookupInfo/{attributeId}", async (int attributeId) =>
    await repository.GetLookupInfo(attributeId, LookupPickerItems)).RequireAuthorization();

app.MapGet("/LookupSearch/{attributeId},{nRows}/{term?}", async (int attributeId, int nRows, string? term) =>
    await repository.SearchLookups(attributeId, term, nRows)).RequireAuthorization();

// changing patient values, a row at a time (ValueEditor); a refused change comes back as { ok: false, message }
app.MapPost("/SaveRow", async (Photon.SaveRowRequest request, ClaimsPrincipal user) =>
    await editor.SaveRow(request, user.Identity?.Name ?? "?")).RequireAuthorization("Edit");

app.MapPost("/DeleteRow", async (Photon.DeleteRowRequest request, ClaimsPrincipal user) =>
    await editor.DeleteRow(request, user.Identity?.Name ?? "?")).RequireAuthorization("Edit");

app.MapGet("/EntityTypes", async () =>
    await repository.GetEntityTypes()).RequireAuthorization();

app.MapGet("/FilteredLookups/{attributeId},{searchTerm},{nRows}", async (int attributeId, string? searchTerm, int nRows) =>
    await repository.GetFilteredLookups(attributeId, searchTerm, nRows)).RequireAuthorization();

app.MapGet("/AttributeConfig/{attributeId}", async (int attributeId) =>
    await repository.GetAttributeConfig(attributeId)).RequireAuthorization();

app.MapGet("/AttributeUse/{attributeId}", async (int attributeId) =>
    await repository.GetAttributeUse(attributeId)).RequireAuthorization();

app.MapGet("/ViewValues/{viewId},{entityid},{page}", async (int viewId, int entityId, int page = 0) =>
    await quark.AddCalculatedValues(viewId, entityId, page, await repository.GetViewValues(viewId, entityId, page))).RequireAuthorization();

// POST: the body carries the answers to the procedure's prompt()/yes() questions so far (any text)
app.MapPost("/RunQuark", async (Photon.RunQuarkRequest request) =>
    await quark.RunProcedure(request.ProcedureId, request.EntityId, request.X, request.Y, request.Answers ?? [],
        request.P2, request.P3, request.P4, request.CompileOnly, request.SessionNumber)).RequireAuthorization();

app.MapGet("/IdValues/{entityid}", async (int entityId) =>
    await repository.GetIdValues(entityId)).RequireAuthorization();

app.MapGet("/LongText/{entityId},{attributeId},{seq}", async (int entityId, int attributeId, int seq) =>
{
    var data = await repository.GetLongText(entityId, attributeId, seq);
    return Results.Ok(new { text = data });
}).RequireAuthorization();

app.MapGet("/Indexes/{indexTypeId},{page},{nRows}/{searchterm}", async (int indexTypeId, string searchterm = "", int page = 0, int nRows = 16) =>
    await repository.GetIndexes(indexTypeId, page, nRows, searchterm)).RequireAuthorization();

app.MapGet("/lookups/{attributeId},{page},{nRows}", async (int attributeId, int page, int nRows) =>
    await repository.GetLookups(attributeId, page, nRows)).RequireAuthorization();

app.MapGet("/DatedValues/{entityId},{attributeId}", (int entityId, short attributeId) =>
    repository.GetDatedValues(entityId, attributeId)).RequireAuthorization();

app.MapGet("/NPages/{viewId},{entityId}", (short viewId, int entityId) =>
    repository.NPages(viewId, entityId)).RequireAuthorization();

app.MapGet("/Menu/{Id}", (short id) =>
    repository.GetMenu(id)).RequireAuthorization();

app.MapGet("/user", [Authorize(AuthenticationSchemes = NegotiateDefaults.AuthenticationScheme)] async (ClaimsPrincipal user) =>
{
    return Results.Ok(new InitialResponse
    {
        userName = user.Identity?.Name ?? string.Empty,
        requireNetworkLogin = builder.Configuration.GetValue<bool>("AuthSettings:RequireNetworkLogin")
    });
});

app.MapPost("/login", [Authorize(AuthenticationSchemes = NegotiateDefaults.AuthenticationScheme)] async (LoginRequest request, HttpContext httpContext, IConfiguration config) =>
{
    // Diagnostic: who the Negotiate (or IIS Windows) handshake says the caller is. A service/gMSA
    // account here means IIS served the request anonymously or a proxy authenticated as itself.
    Log.Information("Login request authenticated as {Name} (type {AuthType}, X-Forwarded-For {Forwarded})",
        httpContext.User.Identity?.Name,
        httpContext.User.Identity?.AuthenticationType,
        httpContext.Request.Headers["X-Forwarded-For"].ToString());

    var resp = new LoginResponse();
    ClaimsPrincipal princ ;
    var allowedRoles = new HashSet<string>(config.GetSection("AuthSettings:AllowedRoles").Get<string[]>() ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
    
    if (builder.Configuration.GetValue<bool>("AuthSettings:RequireNetworkLogin"))
    {
        if (string.IsNullOrWhiteSpace(request.userName) || string.IsNullOrWhiteSpace(request.nPwd))
        {
            resp.IsAuthenticated = false;
            resp.Message = "Username and password are required.";
            return Results.Ok(resp);
        }
        string domain = "";
        string username = request.userName.Trim();

        if (username.Contains('\\'))
        {
            var parts = username.Split('\\', 2);
            domain = parts[0];
            username = parts[1];
        }
        else if (username.Contains('@'))
        {
            // Handle UPN format (e.g., pamJamesT@uhb.nhs.uk)
            var parts = username.Split('@', 2);
            username = parts[0];
            domain = parts[1];
        }

        if (!WindowsAuthHelper.ValidateAdCredentialsLdaps(domain, username, request.nPwd, out string error))
        {
            resp.IsAuthenticated = false;
            resp.Message = $"Login failed for {domain}\\{username}. Reason: {error}";
            
            Log.Warning($"Login failed for {domain}\\{username}. Reason: {error}");
            return Results.Ok(resp);
        }

        // Credentials are valid! 
        // Fetch roles from AD or your database and issue a session cookie / JWT for your petite-vue app
        var roles = WindowsAuthHelper.GetUserRoles(domain, username);

        string fullUserName = $"{domain}\\{username}";

        // 4. Build ClaimsIdentity and ClaimsPrincipal
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.Name, fullUserName),
            new Claim(ClaimTypes.NameIdentifier, fullUserName)
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
        }

        var claimsIdentity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        princ = new ClaimsPrincipal(claimsIdentity);


    } else
    {
        princ = httpContext.User; 
    }
    // Resolve each claim once (GetClaimName translates group SIDs to names, which is slow).
    var claimNames = princ.Claims.Select(WindowsAuthHelper.GetClaimName)
        .Where(n => n.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var matchedRoles = claimNames.Where(allowedRoles.Contains).ToList();
    if (matchedRoles.Count == 0)
    {
        resp.IsAuthenticated = false;
        resp.Message = $"User {request.userName} is not in any allowed roles.";
        Log.Warning("User {UserName} attempted to log in but is not in any allowed roles.", request.userName);
        return Results.Ok(resp);
    }

    try
    {
        var userStarter = await repository.TryLogin(request.pPwd, httpContext.User.Identity?.Name ?? request.userName);
        if (userStarter == null)
        {
            resp.IsAuthenticated = false;
            resp.Message = "Password does not match any in Proton.";
            Log.Warning("User {UserName} attempted to log in but provided an incorrect Proton password.", request.userName);
            return Results.Ok(resp);
        }  
        Log.Information("User {UserName} logged in successfully.", request.userName);
        resp.Message = "Login successful, loading...";
        resp.IsAuthenticated = true;
        resp.UserStarter = userStarter;

        var adminRoles = new HashSet<string>(config.GetSection("AuthSettings:AdminRoles").Get<string[]>() ?? [], StringComparer.OrdinalIgnoreCase);

        // Keep the cookie small: only the name and the roles Photon checks. A Windows principal
        // carries a groupsid claim for every AD group (nested ones too); serialised into the
        // cookie, that can exceed the server's request-header limit (HTTP 400 "request header
        // too long") for users in many groups, on every request until the cookie is cleared.
        var userName = princ.Identity?.Name ?? request.userName ?? string.Empty;
        var cookieClaims = new List<Claim>
        {
            new(ClaimTypes.Name, userName),
            new(ClaimTypes.NameIdentifier, userName)
        };
        cookieClaims.AddRange(matchedRoles.Select(r => new Claim(ClaimTypes.Role, r)));
        if (claimNames.Any(adminRoles.Contains))
        {
            resp.IsAdmin = true;
            cookieClaims.Add(new Claim(ClaimTypes.Role, AdminRole));
        }
        var editRoles = new HashSet<string>(config.GetSection("AuthSettings:EditRoles").Get<string[]>() ?? [], StringComparer.OrdinalIgnoreCase);
        if (claimNames.Any(editRoles.Contains))
        {
            resp.CanEdit = true;
            cookieClaims.Add(new Claim(ClaimTypes.Role, EditRole));
        }
        var cookiePrincipal = new ClaimsPrincipal(
            new ClaimsIdentity(cookieClaims, CookieAuthenticationDefaults.AuthenticationScheme));

        await httpContext.SignInAsync(
        CookieAuthenticationDefaults.AuthenticationScheme,
        cookiePrincipal,
        new AuthenticationProperties
        {
            IsPersistent = false, // Session cookie (clears when browser closes)
            ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30)
        });

        return Results.Ok(resp);
    }
    catch (Exception ex)
    {
        Log.Error(ex, "Error during login attempt.");
        resp.Message = "An error occurred during login: " + ex.Message;
        resp.IsAuthenticated = false;
        return Results.Ok(resp);
    }
});


// ---- Admin page: edit metadata (attributes, views, lookups, menus, ...); see AdminRepository ----
Photon.AdminRepository adminRepository = new(connectionString);
var admin = app.MapGroup("/Admin").RequireAuthorization("Admin");

// AdminException (bad value, row in use, ...) → 400 with its message for the page to show
static async Task<IResult> AdminCall(Func<Task<object?>> call)
{
    try
    {
        return Results.Ok(await call());
    }
    catch (Photon.AdminException ex)
    {
        return Results.BadRequest(new { message = ex.Message });
    }
}

// query-string values other than q are exact-match column filters, e.g. ?ViewId=12
static IEnumerable<KeyValuePair<string, string>> AdminFilters(HttpRequest request) =>
    request.Query.Where(q => !string.Equals(q.Key, "q", StringComparison.OrdinalIgnoreCase))
        .Select(q => new KeyValuePair<string, string>(q.Key, q.Value.ToString()));

admin.MapGet("/Tables", () => AdminCall(async () => await adminRepository.GetTables()));

admin.MapGet("/Rows/{table},{page},{nRows}", (string table, int page, int nRows, string? q, HttpRequest request) =>
    AdminCall(async () => await adminRepository.GetRows(table, page, nRows, q, AdminFilters(request))));

admin.MapGet("/Options/{table}", (string table, string? q, int? n) =>
    AdminCall(async () => await adminRepository.GetOptions(table, q, Math.Clamp(n ?? 30, 1, 200))));

admin.MapGet("/NextKey/{table}", (string table, HttpRequest request) =>
    AdminCall(async () => await adminRepository.NextKey(table, AdminFilters(request))));

admin.MapPost("/Save/{table}", (string table, Photon.AdminSaveRequest body, ClaimsPrincipal user) =>
    AdminCall(async () =>
    {
        var key = await adminRepository.Save(table, body, user.Identity?.Name ?? "");
        quark.ClearMetadataCache();
        return key;
    }));

admin.MapPost("/Delete/{table}", (string table, Dictionary<string, System.Text.Json.JsonElement> key, ClaimsPrincipal user) =>
    AdminCall(async () =>
    {
        await adminRepository.Delete(table, key, user.Identity?.Name ?? "");
        quark.ClearMetadataCache();
        return null;
    }));

app.Run();
