using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.IdentityModel.Tokens;
using skpd_multi_tenant_api.Endpoints;
using skpd_multi_tenant_api.Middleware;
using skpd_multi_tenant_api.Options;
using skpd_multi_tenant_api.Services;

var bootstrapEnvironmentName = DeploymentEnvironmentContract.ResolveProcessEnvironment();
var localEnvironment = LocalEnvironmentBootstrap.Load(
    bootstrapEnvironmentName,
    ".env.local",
    Environment.GetEnvironmentVariable("ALLOW_QA_LOCAL_ENV"));

var builder = WebApplication.CreateBuilder(args);

var deploymentSafety = DeploymentSafetyValidator.Validate(
    builder.Environment.EnvironmentName,
    builder.Configuration);
var configuredOpenApi = builder.Configuration
    .GetSection(OpenApiOptions.SectionName)
    .Get<OpenApiOptions>() ?? new OpenApiOptions();
var openApiEnabled = OpenApiPolicy.Resolve(builder.Environment.EnvironmentName, configuredOpenApi.Enabled);

var isProduction = builder.Environment.IsProduction();
var allowedHosts = builder.Configuration["AllowedHosts"];
if (isProduction && (string.IsNullOrWhiteSpace(allowedHosts) || allowedHosts.Trim() == "*"))
    throw new InvalidOperationException("AllowedHosts wajib berupa allowlist hostname exact pada production.");

var configuredCors = builder.Configuration
    .GetSection(AppCorsOptions.SectionName)
    .Get<AppCorsOptions>() ?? new AppCorsOptions();
var corsOrigins = configuredCors.AllowedOrigins;
if (!isProduction && corsOrigins.Length == 0)
    corsOrigins = ["http://localhost:3005", "https://localhost:3005"];
corsOrigins = CorsOriginValidator.Validate(corsOrigins, isProduction);

var reverseProxy = builder.Configuration
    .GetSection(ReverseProxyOptions.SectionName)
    .Get<ReverseProxyOptions>() ?? new ReverseProxyOptions();
if (!isProduction && reverseProxy.KnownProxies.Length == 0 && reverseProxy.KnownNetworks.Length == 0)
    reverseProxy.KnownProxies = ["127.0.0.1", "::1"];
if (isProduction && reverseProxy.KnownProxies.Length == 0 && reverseProxy.KnownNetworks.Length == 0)
    throw new InvalidOperationException("ReverseProxy:KnownProxies atau ReverseProxy:KnownNetworks wajib diisi pada production.");

var mainOrigin = ExactOriginValidator.ValidateConfiguredOrigin(
    builder.Configuration[$"{BrowserSecurityOptions.SectionName}:MainOrigin"]
    ?? builder.Configuration["MAIN_ORIGIN"],
    isProduction);
var accessCookieName = isProduction ? "__Secure-skpd-access" : "skpd-access";
var antiforgeryCookieName = isProduction ? "__Host-skpd-csrf" : "skpd-csrf";
var configuredOtp = builder.Configuration.GetSection(OtpOptions.SectionName).Get<OtpOptions>() ?? new OtpOptions();
if (!isProduction && string.IsNullOrWhiteSpace(configuredOtp.HashKey))
    configuredOtp.HashKey = "development-only-otp-hash-key-change-me";
if (configuredOtp.HashKey.Length < 32)
    throw new InvalidOperationException("Otp:HashKey wajib memiliki minimal 32 karakter.");
if (configuredOtp.ExpiryMinutes is < 1 or > 15 || configuredOtp.MaxAttempts is < 1 or > 10)
    throw new InvalidOperationException("Otp:ExpiryMinutes atau Otp:MaxAttempts berada di luar batas aman.");

var configuredSmtp = builder.Configuration.GetSection(SmtpOptions.SectionName).Get<SmtpOptions>() ?? new SmtpOptions();
if (isProduction && configuredSmtp.DisableSend)
    throw new InvalidOperationException("Smtp:DisableSend hanya boleh dipakai pada environment non-production.");

var configuredMedia = builder.Configuration.GetSection(MediaOptions.SectionName).Get<MediaOptions>() ?? new MediaOptions();
configuredMedia.PublicOrigin = builder.Configuration[$"{MediaOptions.SectionName}:PublicOrigin"]
                               ?? builder.Configuration["MEDIA_ORIGIN"]
                               ?? configuredMedia.PublicOrigin;
configuredMedia.NormalizeAndValidate(builder.Environment);

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
                               | ForwardedHeaders.XForwardedProto
                               | ForwardedHeaders.XForwardedHost;
    options.ForwardLimit = 1;
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();

    foreach (var value in reverseProxy.KnownProxies)
    {
        if (!IPAddress.TryParse(value, out var address))
            throw new InvalidOperationException($"ReverseProxy:KnownProxies berisi IP tidak valid: '{value}'.");
        options.KnownProxies.Add(address);
    }

    foreach (var value in reverseProxy.KnownNetworks)
    {
        var parts = value.Split('/', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2
            || !IPAddress.TryParse(parts[0], out var prefix)
            || !int.TryParse(parts[1], out var prefixLength))
        {
            throw new InvalidOperationException($"ReverseProxy:KnownNetworks berisi CIDR tidak valid: '{value}'.");
        }

        options.KnownIPNetworks.Add(new System.Net.IPNetwork(prefix, prefixLength));
    }
});

builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.Configure<SmtpOptions>(builder.Configuration.GetSection(SmtpOptions.SectionName));
builder.Services.Configure<TenantResolutionOptions>(
    builder.Configuration.GetSection(TenantResolutionOptions.SectionName));
builder.Services.Configure<BrowserSecurityOptions>(options => options.MainOrigin = mainOrigin);
builder.Services.Configure<RefreshTokenCompatibilityOptions>(
    builder.Configuration.GetSection(RefreshTokenCompatibilityOptions.SectionName));
builder.Services.Configure<OtpOptions>(options =>
{
    options.ExpiryMinutes = configuredOtp.ExpiryMinutes;
    options.MaxAttempts = configuredOtp.MaxAttempts;
    options.HashKey = configuredOtp.HashKey;
});
builder.Services.Configure<MediaOptions>(options =>
{
    options.PublicOrigin = configuredMedia.PublicOrigin;
    options.StorageRoot = configuredMedia.StorageRoot;
    options.MaxImageBytes = configuredMedia.MaxImageBytes;
    options.MaxPdfBytes = configuredMedia.MaxPdfBytes;
    options.LegacyAllowedHosts = configuredMedia.LegacyAllowedHosts;
    options.AllowLegacyExternalRead = configuredMedia.AllowLegacyExternalRead;
    options.AllowExternalWrite = configuredMedia.AllowExternalWrite;
});
builder.Services.AddSingleton(TimeProvider.System);
var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>()
                 ?? throw new InvalidOperationException("Konfigurasi Jwt belum benar.");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateIssuerSigningKey = true,
            ValidateLifetime = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidAudience = jwtOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.SecretKey)),
            RoleClaimType = "role",
            NameClaimType = JwtRegisteredClaimNames.UniqueName
        };

        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                context.Token = RequestTokenResolver.Resolve(context.Request, accessCookieName);
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = antiforgeryCookieName;
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = isProduction
        ? CookieSecurePolicy.Always
        : CookieSecurePolicy.SameAsRequest;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.Path = "/";
    options.Cookie.IsEssential = true;
});

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("PublicPolicy", context =>
    {
        // Authenticated users get a generous limit
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var userId = context.User.FindFirst("sub")?.Value ?? "authenticated";
            return RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: $"user_{userId}",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 120,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 0
                });
        }

        // Anonymous users get a stricter limit per IP
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"anon_{ip}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
    });

    options.AddPolicy("AuthPolicy", context =>
    {
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: $"auth_{ip}",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
    });
});

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.SetIsOriginAllowed(origin => CorsOriginValidator.IsAllowed(origin, corsOrigins))
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials();
    });
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("CanCreateBerita", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "create_berita" || c.Value == "manage_all")));

    options.AddPolicy("CanEditBerita", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "edit_berita" || c.Value == "manage_all")));

    options.AddPolicy("CanDeleteBerita", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "delete_berita" || c.Value == "manage_all")));

    options.AddPolicy("CanPublishBerita", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "publish_berita" || c.Value == "manage_all")));

    options.AddPolicy("CanCreateCategory", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "create_category" || c.Value == "manage_all")));

    options.AddPolicy("CanEditCategory", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "edit_category" || c.Value == "manage_all")));

    options.AddPolicy("CanDeleteCategory", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "delete_category" || c.Value == "manage_all")));

    options.AddPolicy("ManageAll", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "manage_all")));

    options.AddPolicy("CanViewBerita", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "view_berita" || c.Value == "manage_all")));

    options.AddPolicy("CanViewCategory", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "view_category" || c.Value == "manage_all")));

    options.AddPolicy("CanViewSkpd", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "view_skpd" || c.Value == "manage_all")));

    options.AddPolicy("CanViewPages", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "view_pages" || c.Value == "manage_all")));

    options.AddPolicy("CanCreatePage", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "create_page" || c.Value == "manage_all")));

    options.AddPolicy("CanEditPage", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "edit_page" || c.Value == "manage_all")));

    options.AddPolicy("CanDeletePage", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "delete_page" || c.Value == "manage_all")));

    options.AddPolicy("CanPublishPage", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "publish_page" || c.Value == "manage_all")));

    options.AddPolicy("CanCreateSkpd", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "create_skpd" || c.Value == "manage_all")));

    options.AddPolicy("CanEditSkpd", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "edit_skpd" || c.Value == "manage_all")));

    options.AddPolicy("CanDeleteSkpd", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "delete_skpd" || c.Value == "manage_all")));

    options.AddPolicy("CanViewUsers", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "view_users" || c.Value == "manage_all")));

    options.AddPolicy("CanCreateUser", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "create_user" || c.Value == "manage_all")));

    options.AddPolicy("CanEditUser", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "edit_user" || c.Value == "manage_all")));

    options.AddPolicy("CanDeleteUser", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "delete_user" || c.Value == "manage_all")));

    options.AddPolicy("CanViewRoles", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "assign_role" || c.Value == "manage_all")));

    options.AddPolicy("CanManageRoles", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "assign_role" || c.Value == "manage_all")));

    options.AddPolicy("CanViewAuditLogs", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "view_audit_logs" || c.Value == "manage_all")));

    options.AddPolicy("CanViewMedia", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "view_media" ||
                c.Value == "upload_media" ||
                c.Value == "delete_media" ||
                c.Value == "manage_all")));

    options.AddPolicy("CanUploadMedia", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "upload_media" || c.Value == "manage_all")));

    options.AddPolicy("CanDeleteMedia", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "delete_media" || c.Value == "manage_all")));

    options.AddPolicy("CanViewMenu", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "view_menu" ||
                c.Value == "create_menu" ||
                c.Value == "edit_menu" ||
                c.Value == "delete_menu" ||
                c.Value == "manage_all")));

    options.AddPolicy("CanCreateMenu", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "create_menu" || c.Value == "manage_all")));

    options.AddPolicy("CanEditMenu", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "edit_menu" || c.Value == "manage_all")));

    options.AddPolicy("CanDeleteMenu", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "delete_menu" || c.Value == "manage_all")));

    options.AddPolicy("CanManageSettings", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c => c.Value == "manage_settings" || c.Value == "manage_all")));

    options.AddPolicy("CanManageSkpdHero", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "manage_skpd_hero_settings" ||
                c.Value == "manage_skpd_sections" ||
                c.Value == "manage_all")));

    options.AddPolicy("CanManageSkpdSections", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "manage_skpd_sections" ||
                c.Value == "manage_all")));

    options.AddPolicy("CanManageSkpdTemplates", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "manage_skpd_templates" ||
                c.Value == "manage_all")));

    options.AddPolicy("CanManageTemplates", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "manage_templates" ||
                c.Value == "manage_all")));

    options.AddPolicy("CanManageCustomCss", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "manage_custom_css" ||
                c.Value == "manage_all")));

    options.AddPolicy("CanViewSectionDefinitions", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "manage_skpd_sections" ||
                c.Value == "manage_templates" ||
                c.Value == "manage_all")));

    options.AddPolicy("CanManageSectionDefinitions", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "manage_templates" ||
                c.Value == "manage_all")));

    options.AddPolicy("CanManageSkpdWidgets", policy =>
        policy.RequireAssertion(ctx =>
            ctx.User.FindAll("permission").Any(c =>
                c.Value == "manage_skpd_widgets" ||
                c.Value == "manage_all")));
});
builder.Services.AddHttpContextAccessor();
builder.Services.AddEndpointsApiExplorer();
if (openApiEnabled)
    builder.Services.AddSwaggerGen();
builder.Services.AddMemoryCache();
builder.Services.AddHealthChecks()
    .AddCheck<DatabaseReadinessHealthCheck>(
        "database",
        failureStatus: Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Unhealthy,
        tags: ["ready"],
        timeout: TimeSpan.FromSeconds(3));

builder.Services.AddSingleton<IMySqlConnectionFactory, MySqlConnectionFactory>();
builder.Services.AddSingleton<IDatabaseReadinessProbe, MySqlDatabaseReadinessProbe>();
builder.Services.AddScoped<ISkpdService, SkpdService>();
builder.Services.AddScoped<IOtpService, OtpService>();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<IAuthCookieService, AuthCookieService>();
builder.Services.AddScoped<ITenantResolver, TenantResolver>();
builder.Services.AddScoped<IBeritaService, BeritaService>();
builder.Services.AddScoped<ICategoryService, CategoryService>();
builder.Services.AddScoped<ITagService, TagService>();
builder.Services.AddScoped<IPenggunaService, PenggunaService>();
builder.Services.AddScoped<IRoleService, RoleService>();
builder.Services.AddScoped<IAuditService, AuditService>();
builder.Services.AddScoped<IStatsService, StatsService>();
builder.Services.AddScoped<IAuditLogService, AuditLogService>();
builder.Services.AddScoped<ISettingsService, SettingsService>();
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<IMediaService, MediaService>();
builder.Services.AddScoped<IMediaUrlPolicy, MediaUrlPolicy>();
builder.Services.AddScoped<IMediaUploadService, MediaUploadService>();
builder.Services.AddScoped<IMediaReferenceService, MediaReferenceService>();
builder.Services.AddScoped<IMenuService, MenuService>();
builder.Services.AddScoped<ISkpdHeroSettingsService, SkpdHeroSettingsService>();
builder.Services.AddScoped<ISkpdSectionsService, SkpdSectionsService>();
builder.Services.AddScoped<ISkpdTemplatesService, SkpdTemplatesService>();
builder.Services.AddSingleton<ICustomCssValidationService, CustomCssValidationService>();
builder.Services.AddScoped<ICustomCssService, CustomCssService>();
builder.Services.AddScoped<ISkpdWidgetService, SkpdWidgetService>();
builder.Services.AddScoped<ITemplateService, TemplateService>();
builder.Services.AddScoped<ITemplateSectionService, TemplateSectionService>();
builder.Services.AddScoped<ILoginAttemptIpService, LoginAttemptIpService>();
builder.Services.AddScoped<IPageService, PageService>();
builder.Services.AddScoped<ISettingHeroSlideService, SettingHeroSlideService>();
builder.Services.AddSingleton<IPublicRenderConfigCache, PublicRenderConfigCache>();
builder.Services.AddScoped<IPublicRenderConfigService, PublicRenderConfigService>();
builder.Services.AddScoped<IPublicRenderConfigInvalidator, PublicRenderConfigInvalidator>();
builder.Services.AddScoped<IPublicSitemapService, PublicSitemapService>();
builder.Services.AddScoped<ISectionDefinitionService, SectionDefinitionService>();

var app = builder.Build();

app.Logger.LogInformation(
    "Configuration source category: {SourceCategory}. Deployment safety disabled flags: {DisabledFlags}.",
    localEnvironment.SourceCategory,
    string.Join(",", deploymentSafety.DisabledFlags));
if (openApiEnabled && builder.Environment.IsStaging())
    app.Logger.LogWarning("OpenAPI enabled on Staging; edge IP protection is required.");

var refreshCompatibility = app.Services
    .GetRequiredService<Microsoft.Extensions.Options.IOptions<RefreshTokenCompatibilityOptions>>()
    .Value;
if (TimeProvider.System.GetUtcNow() < refreshCompatibility.PlaintextCompatibilityCutoffUtc)
{
    app.Logger.LogWarning(
        "Legacy plaintext refresh-token compatibility is enabled until {CutoffUtc}. No token value is logged.",
        refreshCompatibility.PlaintextCompatibilityCutoffUtc);
}
else
{
    app.Logger.LogInformation(
        "Legacy plaintext refresh-token compatibility is disabled after cutoff {CutoffUtc}.",
        refreshCompatibility.PlaintextCompatibilityCutoffUtc);
}

app.UseForwardedHeaders();
if (openApiEnabled)
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("AllowFrontend");
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        if (context.Context.Request.Path.StartsWithSegments("/uploads"))
        {
            context.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            context.Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (context.Context.Response.ContentType?.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase) == true)
                context.Context.Response.Headers.ContentDisposition = "attachment";
        }
    }
});

app.UseMiddleware<AuthResponseSecurityMiddleware>();
app.UseAuthentication();
app.UseMiddleware<BrowserCsrfMiddleware>();
app.UseAuthorization();
app.UseRateLimiter();

app.UseSkpdValidation();

app.MapGet("/", () => Results.Ok(new
{
    name = "Website Terintegrasi SKPD Kabupaten Merauke API",
    mode = "Multi-Tenancy + Dynamic Subdomain + API Gateway Ready"
}));

app.MapApplicationHealthEndpoints();

app.MapAuthEndpoints();
app.MapSkpdEndpoints();
app.MapBeritaEndpoints();
app.MapCategoryEndpoints();
app.MapTagEndpoints();
app.MapUploadEndpoints();
app.MapPenggunaEndpoints();
app.MapRoleEndpoints();
app.MapStatsEndpoints();
app.MapAuditLogEndpoints();
app.MapSettingsEndpoints();
app.MapNotificationEndpoints();
app.MapMediaEndpoints();
app.MapMenuEndpoints();
app.MapSkpdHeroSettingsEndpoints();
app.MapSkpdSectionsEndpoints();
app.MapSkpdTemplatesEndpoints();
app.MapSkpdWidgetEndpoints();
app.MapTemplateEndpoints();
app.MapTemplateSectionEndpoints();
app.MapLoginAttemptIpEndpoints();
app.MapPageEndpoints();
app.MapSettingHeroSlideEndpoints();
app.MapPublicRenderConfigEndpoints();
app.MapPublicSitemapEndpoints();
app.MapSectionDefinitionEndpoints();

app.Run();
