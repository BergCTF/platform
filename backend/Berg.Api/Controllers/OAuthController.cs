using System.Security.Claims;
using Berg.Api.Configuration;
using Berg.Api.Db;
using Berg.Api.Notifications;
using Berg.Api.Services;
using Discord.Rest;
using MediatR;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Primitives;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using UUIDNext;

namespace Berg.Api.Controllers;

[ApiController]
[ApiExplorerSettings(IgnoreApi = true)]
public class OAuthController(
    ILogger<OAuthController> logger,
    BergDbContext dbContext,
    BergMetrics metrics,
    InfraConfig infraConfig,
    DiscordConfig discordConfig,
    GenericOpenIdConfig genericOpenIdConfig,
    IMediator mediator) : Controller
{
    private const string BannedDescription = "This account has been temporarily banned.";

    private IActionResult ForbidBanned() =>
        Forbid(new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = OpenIddictConstants.Errors.AccessDenied,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = BannedDescription
        }), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);

    [HttpPost]
    [Route(Constants.Endpoints.Token)]
    [IgnoreAntiforgeryToken]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Token()
    {
        var request = HttpContext.GetOpenIddictServerRequest();
        if (request == null)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Invalid request",
                Detail = "The request is not a valid OAuth 2.0 request"
            });
        }
        if (request.IsPasswordGrantType())
        {
            if (!Guid.TryParse(request.Username, out var userId))
            {
                var properties = new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = OpenIddictConstants.Errors.InvalidRequest,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                        "The username format is invalid. Must be a guid."
                });
                return Forbid(properties, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            }
            var apiKeyHash = Helpers.GetApiKeyHash(request.Password ?? "", userId);

            var player = dbContext.Players.SingleOrDefault(u => u.Id == userId && u.ApiKeyHash == apiKeyHash);
            if (player is { IsBanned: true })
                return ForbidBanned();
            if (player == null)
            {
                var properties = new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = OpenIddictConstants.Errors.InvalidRequest,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                        "The username/password pair is invalid. " +
                        "Ensure that you are using your user guid as the username and " +
                        "your API key as the password."
                });

                return Forbid(properties, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            }

            var identity = CreateClaimsIdentityForPlayer(player, Constants.LoginTypes.ApiKey,
                player.Roles ?? []);

            return SignIn(new ClaimsPrincipal(identity), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }
        if (request.IsAuthorizationCodeGrantType() || request.IsRefreshTokenGrantType())
        {
            var result = await HttpContext.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            var playerId = Guid.Parse(result.Principal?.FindFirstValue(OpenIddictConstants.Claims.Subject)
                                    ?? Guid.Empty.ToString());

            var player = dbContext.Players.SingleOrDefault(u => u.Id == playerId);
            if (player is { IsBanned: true })
                return ForbidBanned();
            if (player == null)
            {
                var properties = new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = OpenIddictConstants.Errors.InvalidRequest,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                        "The authorization code or refresh token is invalid."
                });

                return Forbid(properties, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            }

            var loginType = result.Principal?.FindFirstValue(Constants.Claims.LoginType)
                            ?? throw new InvalidOperationException("Missing login type claim");
            var identity = CreateClaimsIdentityForPlayer(player, loginType, player.Roles ?? []);

            return SignIn(new ClaimsPrincipal(identity), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        }

        return Forbid(new AuthenticationProperties(new Dictionary<string, string?>
        {
            [OpenIddictServerAspNetCoreConstants.Properties.Error] = OpenIddictConstants.Errors.InvalidGrant,
            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                "The specified grant type is not implemented."
        }), OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    [HttpGet]
    [HttpPost]
    [Route(Constants.Endpoints.Authorization)]
    [AllowAnonymous]
    public async Task<IResult> Authorize(CancellationToken cancellationToken)
    {
        var oauthRequest = HttpContext.GetOpenIddictServerRequest();
        if (oauthRequest == null)
        {
            return Results.BadRequest(new ProblemDetails
            {
                Title = "Invalid request",
                Detail = "The request is not a valid OAuth 2.0 request"
            });
        }

        // Resolve the claims stored in the cookie created after the federated authentication dance.
        // If the principal cannot be found, trigger a new challenge to redirect the user to the federated login.
        //
        // For scenarios where the default authentication handler configured in the ASP.NET Core
        // authentication options shouldn't be used, a specific scheme can be specified here.
        var principal = (await HttpContext.AuthenticateAsync()).Principal;
        if (principal is null)
        {
            var properties = new AuthenticationProperties
            {
                RedirectUri = HttpContext.Request.GetEncodedUrl()
            };

            return Results.Challenge(properties, [Constants.Schemes.FederatedLogin]);
        }

        if (oauthRequest.HasPromptValue("login"))
        {
            // Remove prompt property from redirect url to prevent infinite loop
            var newQuery = new Dictionary<string, StringValues>(HttpContext.Request.Query);
            newQuery.Remove("prompt");
            HttpContext.Request.Query = new QueryCollection(newQuery);

            // Fore reauthentication via challenge
            var properties = new AuthenticationProperties
            {
                RedirectUri = HttpContext.Request.GetEncodedUrl()
            };
            return Results.Challenge(properties, [Constants.Schemes.FederatedLogin]);
        }

        var playerId = Guid.Parse(principal.FindFirstValue(OpenIddictConstants.Claims.Subject)!);
        var player = await dbContext.Players.SingleOrDefaultAsync(u => u.Id == playerId, cancellationToken);

        if (player == null)
        {
            // If we reach this case, the user has the session cookies of a user that doesn't exist in the
            // database yet/anymore.
            return Results.SignOut(new AuthenticationProperties
            {
                RedirectUri = HttpContext.Request.GetEncodedUrl()
            });
        }

        if (player.IsBanned)
        {
            return Results.Forbid(new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = OpenIddictConstants.Errors.AccessDenied,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = BannedDescription
            }), [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
        }

        var identity = CreateClaimsIdentityForPlayer(player, Constants.LoginTypes.Federation,
            player.Roles ?? []);
        return Results.SignIn(new ClaimsPrincipal(identity), properties: null,
            OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// Handles federated login responses.
    ///
    /// If this is the first federated login, the local user is created. If the user already exists, the user
    /// is logged in.
    /// </summary>
    /// <param name="cancellationToken">The CancellationToken of the request</param>
    /// <returns>The tokens in the requested format</returns>
    [HttpGet]
    [HttpPost]
    [Route(Constants.Endpoints.FederationCallback)]
    [AllowAnonymous]
    [IgnoreAntiforgeryToken]
    public async Task<IResult> FederationCallback(CancellationToken cancellationToken)
    {
        var result = await HttpContext.AuthenticateAsync(Constants.Schemes.FederatedLogin);

        string? userId, username, email;
        List<string> roles = [];
        if (string.IsNullOrEmpty(discordConfig.ClientId))
        {
            // Read claims from generic openid issued token
            userId = result.Principal!.FindFirstValue(genericOpenIdConfig.Claims.Id);
            username = result.Principal!.FindFirstValue(genericOpenIdConfig.Claims.Name);
            email = result.Principal!.FindFirstValue(genericOpenIdConfig.Claims.Email);
            roles = result.Principal!.FindAll(genericOpenIdConfig.Claims.Role)
                .Select(c =>
                {
                    if (genericOpenIdConfig.Roles.Player == c.Value)
                        return Constants.Roles.Player;
                    else if (genericOpenIdConfig.Roles.Author == c.Value)
                        return Constants.Roles.Author;
                    else if (genericOpenIdConfig.Roles.Admin == c.Value)
                        return Constants.Roles.Admin;
                    return "";
                })
                .Where(v => v != "")
                .ToList();
        }
        else
        {
            // Read claims from discord
            if (result.Principal == null)
            {
                return Results.Problem(new ProblemDetails
                {
                    Title = "Invalid principal",
                    Detail = "Could not read principal information from authentication result."
                });
            }

            if (result.Principal.FindFirstValue("verified")?.ToLowerInvariant() != "true")
            {
                return Results.BadRequest(new ProblemDetails
                {
                    Title = "Account not verified",
                    Detail = "Your discord account email needs to be verified."
                });
            }

            userId = result.Principal.FindFirstValue("id");
            username = result.Principal.FindFirstValue("username");
            email = result.Principal.FindFirstValue("email");

            var discordUserId = ulong.Parse(userId ?? "0");

            if (discordConfig.PlayerGuildId != 0 && discordConfig.PlayerRoleId != 0 ||
                (discordConfig.AuthorGuildId != 0 && discordConfig.AuthorRoleId != 0) ||
                (discordConfig.AdminGuildId != 0 && discordConfig.AdminRoleId != 0))
            {
                var discordClient = new DiscordRestClient();
                await discordClient.LoginAsync(Discord.TokenType.Bot, discordConfig.BotToken);

                if (discordConfig.AuthorGuildId != 0 && discordConfig.AuthorRoleId != 0)
                {
                    // If configured, assign the author role based on a specific discord role
                    var guildUser = await discordClient.GetGuildUserAsync(discordConfig.AuthorGuildId, discordUserId);
                    if (guildUser != null && guildUser.RoleIds.Contains(discordConfig.AuthorRoleId))
                    {
                        roles.Add(Constants.Roles.Author);
                    }
                }

                if (discordConfig.AdminGuildId != 0 && discordConfig.AdminRoleId != 0)
                {
                    // If configured, assign the admin role based on a specific discord role
                    var guildUser = await discordClient.GetGuildUserAsync(discordConfig.AdminGuildId, discordUserId);
                    if (guildUser != null && guildUser.RoleIds.Contains(discordConfig.AdminRoleId))
                    {
                        roles.Add(Constants.Roles.Admin);
                    }
                }

                if (discordConfig.PlayerGuildId != 0 && discordConfig.PlayerRoleId != 0)
                {
                    // Apply discord server membership check
                    var guildUser = await discordClient.GetGuildUserAsync(discordConfig.PlayerGuildId, discordUserId);
                    if (guildUser == null && roles.Count == 0)
                    {
                        logger.LogDebug("Prevented discord user {DiscordId} from logging in because the the player is not part of the required discord guild.", discordUserId);
                        return Results.Problem(new ProblemDetails
                        {
                            Title = "Missing discord server membership",
                            Detail = "This event requires players to be members of a specific discord server."
                        });
                    }

                    if (guildUser != null && guildUser.RoleIds.Contains(discordConfig.PlayerRoleId))
                    {
                        roles.Add(Constants.Roles.Player);
                    }

                    if (roles.Count == 0)
                    {
                        logger.LogDebug("Prevented discord user {DiscordId} from logging in because the player is missing the required discord role.", discordUserId);
                        return Results.Problem(new ProblemDetails
                        {
                            Title = "Missing discord server role",
                            Detail = "This event requires players to be members of a specific discord role."
                        });
                    }
                }
                else
                {
                    // If no membership check is enforced, grant player role unconditionally
                    roles.Add(Constants.Roles.Player);
                }

                await discordClient.LogoutAsync();
            }
            else
            {
                // If nothing is configured, grant player role unconditionally
                roles.Add(Constants.Roles.Player);
            }
        }

        if (string.IsNullOrEmpty(userId))
        {
            return Results.Problem(new ProblemDetails
            {
                Title = "Missing claim",
                Detail = "The value for the user id claim is missing."
            });
        }
        if (string.IsNullOrEmpty(username))
        {
            return Results.Problem(new ProblemDetails
            {
                Title = "Missing claim",
                Detail = "The value for the user name claim is missing."
            });
        }
        if (string.IsNullOrEmpty(email))
        {
            return Results.Problem(new ProblemDetails
            {
                Title = "Missing claim",
                Detail = "The value for the user email claim is missing."
            });
        }

        if (roles.Count == 0)
        {
            return Results.Problem(new ProblemDetails
            {
                Title = "Missing role",
                Detail = "You need at least one role to continue."
            });
        }

        var player = GetOrCreatePlayerByFederatedId(userId, username, email, roles);
        if (player.IsBanned)
        {
            return Results.Problem(new ProblemDetails
            {
                Title = "Banned",
                Detail = BannedDescription,
                Status = StatusCodes.Status403Forbidden
            });
        }

        var identity = CreateClaimsIdentityForPlayer(player, Constants.LoginTypes.Federation,
            roles);
        var properties = new AuthenticationProperties
        {
            RedirectUri = result.Properties!.RedirectUri
        };
        return Results.SignIn(new ClaimsPrincipal(identity), properties);
    }

    /// <summary>
    /// Handle user logout
    /// </summary>
    /// <returns>The logout response</returns>
    [HttpGet]
    [HttpPost]
    [Route(Constants.Endpoints.EndSession)]
    [AllowAnonymous]
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> Logout()
    {
        var result = await HttpContext.AuthenticateAsync();
        if (!result.Succeeded)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Logout failed",
                Detail = "User is not authenticated"
            });
        }

        return SignOut(CookieAuthenticationDefaults.AuthenticationScheme,
            OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    /// <summary>
    /// Gets a player based on a federated id or creates a new player if it doesn't yet exist
    /// </summary>
    /// <param name="federatedId">The federated id of the player</param>
    /// <param name="federatedUsername">The federated username of the player</param>
    /// <param name="federatedEmail">The federated email of the player</param>
    /// <param name="roles">The roles of the player</param>
    /// <returns>The player object corresponding to the federated id</returns>
    private Player GetOrCreatePlayerByFederatedId(string federatedId, string federatedUsername,
        string federatedEmail, List<string> roles)
    {
        using var activity = Constants.BergActivitySource.StartActivity();
        dbContext.Database.BeginTransaction();
        var player = dbContext.Players.SingleOrDefault(u => u.FederatedId == federatedId);

        if (player == null)
        {
            player = new Player
            {
                Id = Uuid.NewNameBased(infraConfig.PlayerIdNamespace, federatedId),
                Name = federatedUsername,
                Email = federatedEmail,
                FederatedId = federatedId,
                Roles = roles,
                CreatedAt = DateTime.UtcNow,
                Attributes = [],
            };
            dbContext.Players.Add(player);
            var _ = mediator.Publish(new PlayerCreateNotification
            {
                DbPlayer = player,
            });
            metrics.PlayerCreated(player.Id);
        }
        else
        {
            // Update properties every login if they change in the federated idp
            player.Name = federatedUsername;
            player.Email = federatedEmail;
            player.Roles = roles;
        }
        dbContext.SaveChanges();
        dbContext.Database.CommitTransaction();
        return player;
    }

    /// <summary>
    /// Populates all fields necessary in the ClaimsIdentity for token creation
    /// </summary>
    /// <param name="player">The player to create the ClaimsIdentity for</param>
    /// <param name="loginType">The type of authentication that was performed</param>
    /// <param name="roles">The list of roles that should be granted</param>
    /// <returns>The ClaimsIdentity for the given player</returns>
    private static ClaimsIdentity CreateClaimsIdentityForPlayer(Player player, string loginType,
        IEnumerable<string> roles)
    {
        using var activity = Constants.BergActivitySource.StartActivity();
        var identity = new ClaimsIdentity(
            authenticationType: loginType,
            nameType: OpenIddictConstants.Claims.Name,
            roleType: OpenIddictConstants.Claims.Role);

        identity.SetClaim(OpenIddictConstants.Claims.Subject, player.Id.ToString());
        identity.SetClaim(OpenIddictConstants.Claims.Name, player.Name);
        identity.SetClaim(Constants.Claims.LoginType, loginType);
        identity.SetClaims(OpenIddictConstants.Claims.Role, [.. roles]);
        identity.SetAudiences(Constants.ClientIds.Berg);
        var scopes = new HashSet<string>
        {
            OpenIddictConstants.Scopes.Profile,
            OpenIddictConstants.Scopes.Roles, OpenIddictConstants.Scopes.OpenId,
            OpenIddictConstants.Scopes.OfflineAccess
        };
        identity.SetScopes(scopes);
        identity.SetDestinations(claim =>
        {
            var nowhere = Array.Empty<string>();
            var accessTokenOnly = new[] { OpenIddictConstants.Destinations.AccessToken };
            var accessTokenAndIdToken = new[]
            {
                OpenIddictConstants.Destinations.AccessToken, OpenIddictConstants.Destinations.IdentityToken
            };
            return claim.Type switch
            {
                OpenIddictConstants.Claims.Name => accessTokenAndIdToken,
                OpenIddictConstants.Claims.PreferredUsername => accessTokenAndIdToken,
                OpenIddictConstants.Claims.Role => accessTokenAndIdToken,
                "AspNet.Identity.SecurityStamp" => nowhere,
                _ => accessTokenOnly
            };
        });

        return identity;
    }
}