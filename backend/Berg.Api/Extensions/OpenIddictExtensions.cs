using Berg.Api.Configuration;
using Berg.Api.Db;
using Berg.Api.Services;
using k8s;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Client;
using OpenIddict.Validation.AspNetCore;
using Quartz;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Client.OpenIddictClientEvents;

namespace Berg.Api.Extensions;

public sealed class InternalBackChannelReplacement(IConfiguration configuration) :
    IOpenIddictClientHandler<HandleConfigurationResponseContext>
{
    public static OpenIddictClientHandlerDescriptor Descriptor { get; }
        = OpenIddictClientHandlerDescriptor.CreateBuilder<HandleConfigurationResponseContext>()
            .UseSingletonHandler<InternalBackChannelReplacement>()
            .SetOrder(OpenIddictClientHandlers.Discovery.ExtractTokenEndpointClientAuthenticationMethods.Descriptor.Order + 500)
            .SetType(OpenIddictClientHandlerType.Custom)
            .Build();

    public ValueTask HandleAsync(HandleConfigurationResponseContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Only do a rewrite if the internal issuer is set
        var internalIssuer = configuration["GenericOpenId:InternalIssuer"];
        if (string.IsNullOrEmpty(internalIssuer))
            return default;

        var baseUri = new Uri(internalIssuer);
        if (context.Configuration.JsonWebKeySetUri != null)
            context.Configuration.JsonWebKeySetUri = ReplaceBaseUri(baseUri, context.Configuration.JsonWebKeySetUri);
        if (context.Configuration.UserInfoEndpoint != null)
            context.Configuration.UserInfoEndpoint = ReplaceBaseUri(baseUri, context.Configuration.UserInfoEndpoint);
        if (context.Configuration.IntrospectionEndpoint != null)
            context.Configuration.IntrospectionEndpoint = ReplaceBaseUri(baseUri, context.Configuration.IntrospectionEndpoint);
        if (context.Configuration.TokenEndpoint != null)
            context.Configuration.TokenEndpoint = ReplaceBaseUri(baseUri, context.Configuration.TokenEndpoint);
        if (context.Configuration.AuthorizationEndpoint != null && context.Configuration.Issuer != null)
            context.Configuration.AuthorizationEndpoint = ReplaceBaseUri(context.Configuration.Issuer, context.Configuration.AuthorizationEndpoint);
        return default;
    }

    private static Uri ReplaceBaseUri(Uri baseUri, Uri uri)
    {
        var builder = new UriBuilder(baseUri)
        {
            Path = uri.PathAndQuery
        };
        return builder.Uri;
    }
}

public class DynamicAuthenticatedPlayerRequirement : IAuthorizationRequirement
{
}

public class DynamicAuthenticatedUserAuthorizationHandler(
    ILogger<DynamicAuthenticatedUserAuthorizationHandler> logger,
    CtfConfig ctfConfig
) : AuthorizationHandler<DynamicAuthenticatedPlayerRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context, DynamicAuthenticatedPlayerRequirement requirement)
    {
        if (ctfConfig.AllowAnonymousAccess)
        {
            context.Succeed(requirement);
        }
        else
        {
            if (!(context.User.Identity?.IsAuthenticated ?? false))
            {
                context.Fail(new AuthorizationFailureReason(this, "Anonymous access is disabled, but user is not logged in."));
                logger.LogDebug("Anonymous access is disabled, but user is not logged in.");
                return Task.CompletedTask;
            }

            var roleClaims = context.User.GetClaims(Claims.Role);
            if (roleClaims.Contains(Constants.Roles.Player) ||
                roleClaims.Contains(Constants.Roles.Author) ||
                roleClaims.Contains(Constants.Roles.Admin))
            {
                context.Succeed(requirement);
            }
            else
            {
                context.Fail(new AuthorizationFailureReason(this, "Anonymous access is disabled and the user is logged in but doesn't have at least the player role."));
                logger.LogDebug("Anonymous access is disabled and the user is logged in but doesn't have at least the player role. The user has the following roles: {Roles}", string.Join(",", roleClaims));
            }
        }
        return Task.CompletedTask;
    }
}

public class NotBannedRequirement : IAuthorizationRequirement
{
}

public class NotBannedAuthorizationHandler(
    ILogger<NotBannedAuthorizationHandler> logger,
    BergDbContext dbContext
) : AuthorizationHandler<NotBannedRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, NotBannedRequirement requirement)
    {
        if (!(context.User.Identity?.IsAuthenticated ?? false) ||
            !Guid.TryParse(context.User.FindFirst(Claims.Subject)?.Value, out var playerId))
        {
            context.Succeed(requirement);
            return;
        }

        if (await dbContext.Players.AnyAsync(p => p.Id == playerId && p.IsBanned))
        {
            logger.LogDebug("Rejected request of banned player {PlayerId}", playerId);
            context.Fail(new AuthorizationFailureReason(this, "The player is temporarily banned."));
            return;
        }

        context.Succeed(requirement);
    }
}

public static class OpenIddictBuilder
{
    private static void EnsureProperKeyProviderOutsideDevelopment(WebApplicationBuilder builder)
    {
        if (!builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "UseKubernetesSecretKeyProvider must be enabled outside of development. " +
                "Falling back to the publicly known OpenIddict development certificates " +
                "would allow anyone to forge valid tokens for this deployment.");
        }
    }

    public static void AddOpenIddict(this WebApplicationBuilder builder, Kubernetes kubernetes, KubernetesClientConfiguration kubernetesConfig, InfraConfig infraConfig, DiscordConfig discordConfig, GenericOpenIdConfig genericOpenIdConfig)
    {
        var keyProvider = infraConfig.UseKubernetesSecretKeyProvider ? new KubernetesSecretKeyProvider(kubernetes, kubernetesConfig) : null;

        if (((discordConfig.PlayerGuildId != 0 && discordConfig.PlayerRoleId != 0) ||
            (discordConfig.AuthorGuildId != 0 && discordConfig.AuthorRoleId != 0) ||
            (discordConfig.AdminGuildId != 0 && discordConfig.AdminRoleId != 0)) && string.IsNullOrEmpty(discordConfig.BotToken))
        {
            throw new InvalidOperationException("Discord bot token must be provided if discord role mapping is configured.");
        }

        builder.Services.AddDataProtection()
            .SetApplicationName("Berg");
        if (keyProvider != null)
        {
            builder.Services.Configure<KeyManagementOptions>(options =>
            {
                options.XmlRepository = keyProvider;
            });
        }
        builder.Services.AddQuartz(options =>
        {
            options.UseSimpleTypeLoader();
            options.UseInMemoryStore();
        });
        builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "berg-idp-session";
                options.Cookie.Path = Constants.Endpoints.BasePath;
                options.SlidingExpiration = true;
                options.ExpireTimeSpan = Constants.Lifetimes.FederatedLoginCacheLifetime;
                options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
                    ? CookieSecurePolicy.SameAsRequest
                    : CookieSecurePolicy.Always;

                // Hacky workaround due to https://github.com/dotnet/aspnetcore/issues/9039
                options.Events = new CookieAuthenticationEvents()
                {
                    OnRedirectToLogin = (ctx) =>
                    {
                        ctx.Response.StatusCode = 401;
                        return Task.CompletedTask;
                    },
                    OnRedirectToAccessDenied = (ctx) =>
                    {
                        ctx.Response.StatusCode = 403;
                        return Task.CompletedTask;
                    }
                };
            });
        builder.Services.AddSingleton<IAuthorizationHandler, DynamicAuthenticatedUserAuthorizationHandler>();
        builder.Services.AddScoped<IAuthorizationHandler, NotBannedAuthorizationHandler>();
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(Constants.Policies.Anonymous, policy =>
                policy.RequireAssertion(_ => true));
            options.AddPolicy(Constants.Policies.AnonymousIfAllowedOrPlayer, policy =>
                policy.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)
                    .AddRequirements(new DynamicAuthenticatedPlayerRequirement(), new NotBannedRequirement()));
            options.AddPolicy(Constants.Policies.Player, policy =>
                policy.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .AddRequirements(new NotBannedRequirement())
                    .RequireClaim(Claims.Role, [Constants.Roles.Player, Constants.Roles.Author, Constants.Roles.Admin]));
            options.AddPolicy(Constants.Policies.Author, policy =>
                policy.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .AddRequirements(new NotBannedRequirement())
                    .RequireClaim(Claims.Role, [Constants.Roles.Author, Constants.Roles.Admin]));
            options.AddPolicy(Constants.Policies.Admin, policy =>
                policy.AddAuthenticationSchemes(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme)
                    .RequireAuthenticatedUser()
                    .AddRequirements(new NotBannedRequirement())
                    .RequireClaim(Claims.Role, [Constants.Roles.Admin]));
            // Ensure that if no policy is specified, the endpoint is not usable at all.
            options.AddPolicy("deny-all", policy => policy
                    .RequireAuthenticatedUser()
                    .RequireAssertion(ctx => false));
            options.DefaultPolicy = options.GetPolicy("deny-all")!;
            options.FallbackPolicy = options.GetPolicy("deny-all")!;
        });
        builder.Services.AddOpenIddict()
            .AddCore(options =>
            {
                options.UseEntityFrameworkCore()
                    .UseDbContext<BergDbContext>();
                options.UseQuartz();
            })
            .AddClient(options =>
            {
                options.AllowAuthorizationCodeFlow()
                    .AllowRefreshTokenFlow();

                if (keyProvider != null)
                {
                    options.AddEncryptionKey(keyProvider.ClientEncryptionKey);
                    options.AddSigningKey(keyProvider.ClientSigningKey);
                }
                else
                {
                    EnsureProperKeyProviderOutsideDevelopment(builder);
                    options.AddDevelopmentEncryptionCertificate();
                    options.AddDevelopmentSigningCertificate();
                }

                options.UseAspNetCore()
                    .EnableRedirectionEndpointPassthrough();

                options.UseSystemNetHttp()
                    .SetProductInformation(typeof(Program).Assembly);

                if (!string.IsNullOrEmpty(discordConfig.ClientId))
                {
                    var registration = new OpenIddictClientRegistration()
                    {
                        ProviderName = Constants.Schemes.FederatedLogin,
                        Issuer = new Uri("https://discord.com/"),
                        ClientId = discordConfig.ClientId,
                        ClientSecret = discordConfig.ClientSecret
                                    ?? throw new InvalidOperationException("Discord:ClientSecret is required."),
                        Configuration = new OpenIddictConfiguration()
                        {
                            Issuer = new Uri("https://discord.com/"),
                            AuthorizationEndpoint = new Uri("https://discord.com/oauth2/authorize"),
                            RevocationEndpoint = new Uri("https://discord.com/api/oauth2/token/revoke"),
                            TokenEndpoint = new Uri("https://discord.com/api/oauth2/token"),
                            UserInfoEndpoint = new Uri("https://discord.com/api/users/@me"),
                            AuthorizationResponseIssParameterSupported = true,
                        },
                        RedirectUri = new Uri(Constants.Endpoints.FederationCallback, UriKind.RelativeOrAbsolute)
                    };
                    registration.Configuration.CodeChallengeMethodsSupported.Add("S256");
                    registration.Configuration.ResponseTypesSupported.Add("code");
                    registration.Configuration.GrantTypesSupported.Add("authorization_code");
                    registration.Configuration.ScopesSupported.Add("identify");
                    registration.Configuration.ScopesSupported.Add("email");
                    registration.Scopes.Add("identify");
                    registration.Scopes.Add("email");
                    options.AddRegistration(registration);
                }
                else if (!string.IsNullOrEmpty(genericOpenIdConfig.ClientId))
                {
                    var issuer = genericOpenIdConfig.Issuer
                                    ?? throw new InvalidOperationException("GenericOpenId:Issuer is required.");
                    var secret = genericOpenIdConfig.ClientSecret
                                    ?? throw new InvalidOperationException("GenericOpenId:ClientSecret is required.");
                    var registration = new OpenIddictClientRegistration
                    {
                        ProviderName = Constants.Schemes.FederatedLogin,
                        Issuer = new Uri(issuer),
                        ClientId = genericOpenIdConfig.ClientId,
                        ClientSecret = secret,
                        RedirectUri = new Uri(Constants.Endpoints.FederationCallback, UriKind.RelativeOrAbsolute)
                    };

                    // Only do a rewrite if the internal issuer is set
                    if (!string.IsNullOrEmpty(genericOpenIdConfig.InternalIssuer))
                    {
                        registration.ConfigurationEndpoint =
                            new Uri($"{genericOpenIdConfig.InternalIssuer}/.well-known/openid-configuration");

                        options.AddEventHandler(InternalBackChannelReplacement.Descriptor);
                    }

                    var scopes = genericOpenIdConfig.Scopes ?? [];
                    foreach (var scope in scopes)
                    {
                        registration.Scopes.Add(scope);
                    }
                    options.AddRegistration(registration);
                }
            })
            .AddServer(options =>
            {
                options.SetAuthorizationEndpointUris(Constants.Endpoints.Authorization);
                options.SetTokenEndpointUris(Constants.Endpoints.Token);
                options.SetIntrospectionEndpointUris(Constants.Endpoints.Introspect);
                options.SetEndSessionEndpointUris(Constants.Endpoints.EndSession);
                options.SetUserInfoEndpointUris(Constants.Endpoints.UserInfo);

                options.SetAccessTokenLifetime(Constants.Lifetimes.AccessTokenLifetime);
                options.SetRefreshTokenLifetime(Constants.Lifetimes.RefreshTokenLifetime);

                options.AllowImplicitFlow();
                options.AllowPasswordFlow();
                options.AllowRefreshTokenFlow();
                options.AllowAuthorizationCodeFlow();

                if (keyProvider != null)
                {
                    options.AddEncryptionKey(keyProvider.ServerEncryptionKey);
                    options.AddSigningKey(keyProvider.ServerSigningKey);
                }
                else
                {
                    EnsureProperKeyProviderOutsideDevelopment(builder);
                    options.AddDevelopmentEncryptionCertificate();
                    options.AddDevelopmentSigningCertificate();
                }

                options.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough()
                    .EnableEndSessionEndpointPassthrough()
                    .DisableTransportSecurityRequirement();
            })
            .AddValidation(options =>
            {
                options.EnableTokenEntryValidation();
                options.UseLocalServer();
                options.UseAspNetCore(options =>
                {
                    options.DisableAccessTokenExtractionFromBodyForm();
                });
                options.AddAudiences(Constants.ClientIds.Berg);
            });
    }

    public static async Task InitializeOpenIddictApplicationsAsync(this WebApplication app, AsyncServiceScope scope)
    {
        var appManager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var infraConfig = scope.ServiceProvider.GetRequiredService<InfraConfig>();

        var bergApp = new OpenIddictApplicationDescriptor
        {
            ApplicationType = ApplicationTypes.Web,
            ClientId = Constants.ClientIds.Berg,
            ClientType = ClientTypes.Public,
            Permissions =
            {
                Permissions.Endpoints.Authorization,
                Permissions.Endpoints.Token,
                Permissions.Endpoints.EndSession,
                Permissions.GrantTypes.Implicit,
                Permissions.GrantTypes.Password,
                Permissions.GrantTypes.RefreshToken,
                Permissions.GrantTypes.AuthorizationCode,
                Permissions.ResponseTypes.Token,
                Permissions.ResponseTypes.IdToken,
                Permissions.ResponseTypes.IdTokenToken,
                Permissions.ResponseTypes.Code,
            },
            RedirectUris = {
                new Uri($"https://{infraConfig.PlatformDomain}/swagger/oauth2-redirect.html"),
                new Uri($"https://{infraConfig.PlatformDomain}/frontend/oidc-callback")
            },
            PostLogoutRedirectUris = {
                new Uri($"https://{infraConfig.PlatformDomain}")
            },
        };
        var redirectUris = infraConfig.RedirectUris ?? [];
        foreach (var redirectUri in redirectUris)
        {
            bergApp.RedirectUris.Add(new Uri(redirectUri));
        }

        var postLogoutRedirectUris = infraConfig.PostLogoutRedirectUris ?? [];
        foreach (var redirectUri in postLogoutRedirectUris)
        {
            bergApp.PostLogoutRedirectUris.Add(new Uri(redirectUri));
        }

        var existingBergApp = await appManager.FindByClientIdAsync(bergApp.ClientId);
        if (existingBergApp == null)
        {
            await appManager.CreateAsync(bergApp);
        }
        else
        {
            await appManager.UpdateAsync(existingBergApp, bergApp);
        }
    }
}
