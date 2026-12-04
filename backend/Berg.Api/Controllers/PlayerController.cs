using Berg.Api.Configuration;
using Berg.Api.Db;
using Berg.Api.Models;
using Berg.Api.Notifications;
using Berg.Api.Services;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Player = Berg.Api.Models.Player;

namespace Berg.Api.Controllers;

[ApiController]
[ApiExplorerSettings(GroupName = "berg-api")]
public class PlayerController(ILogger<PlayerController> logger,
    CtfConfig ctfConfig,
    BergDbContext dbContext,
    BergMetrics metrics,
    IChallengeInstanceService challengeInstanceService,
    IOpenIddictTokenManager tokenManager,
    IOpenIddictAuthorizationManager authorizationManager,
    IWebSocketService webSocketService,
    IMediator mediator) : ControllerBase
{
    [HttpGet]
    [Route("/api/players")]
    [Authorize(Policy = Constants.Policies.AnonymousIfAllowedOrPlayer)]
    [ProducesResponseType(typeof(List<Player>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<List<Player>>> ListPlayers(CancellationToken cancel)
    {
        var publicCustomAttributes = GetPublicCustomAttributeNames(ctfConfig);
        var players = await dbContext.Players
            .Include(p => p.Attributes)
            .ToListAsync(cancel);
        return players.Select(p => ToModelPlayer(p, publicCustomAttributes)).ToList();
    }

    [HttpGet]
    [Route("/api/players/{id:guid}")]
    [Authorize(Policy = Constants.Policies.AnonymousIfAllowedOrPlayer)]
    [ProducesResponseType(typeof(Player), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<Player>> GetPlayer([FromRoute] Guid id, CancellationToken cancel)
    {
        var publicCustomAttributes = GetPublicCustomAttributeNames(ctfConfig);
        var player = await dbContext.Players
            .Include(p => p.Attributes)
            .FirstOrDefaultAsync(p => p.Id == id, cancel);
        if (player == null)
            return NotFound();
        return ToModelPlayer(player, publicCustomAttributes);
    }

    [HttpGet]
    [Route("/api/players/current")]
    [Authorize(Policy = Constants.Policies.Player)]
    [ProducesResponseType(typeof(CurrentPlayer), StatusCodes.Status200OK)]
    public async Task<ActionResult<CurrentPlayer>> GetCurrentPlayer(CancellationToken cancel)
    {
        var playerId = Guid.Parse(User.FindFirstValue(OpenIddictConstants.Claims.Subject)!);
        var player = await dbContext.Players
            .Include(p => p.Attributes)
            .SingleAsync(p => p.Id == playerId, cancel);
        return Ok(new CurrentPlayer
        {
            Id = player.Id,
            Name = player.Name,
            Roles = player.Roles ?? [],
            FederatedId = player.FederatedId,
            Attributes = player.Attributes.ToDictionary(a => a.Name, a => a.Value),
            ApiKeyPlaceholder = player.ApiKeyPlaceholder,
        });
    }

    public class AttributesUpdateRequest
    {
        public Dictionary<string, string> Attributes { get; set; } = [];
    }

    [HttpPatch]
    [Route("/api/players/current")]
    [Authorize(Policy = Constants.Policies.Player)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult UpdateCurrentPlayerAttributes(AttributesUpdateRequest attrUpdate)
    {
        var playerId = Guid.Parse(User.FindFirstValue(OpenIddictConstants.Claims.Subject)!);
        var player = dbContext.Players
            .Include(p => p.Attributes)
            .Single(p => p.Id == playerId);
        var configAttributesByName = ctfConfig.PlayerAttributes?
            .ToDictionary(a => a.Name) ?? [];
        foreach (var attr in attrUpdate.Attributes)
        {
            if (!configAttributesByName.TryGetValue(attr.Key, out var configAttr))
                return BadRequest(new ProblemDetails { Title = "Bad Request", Detail = $"Invalid attribute name: {attr.Key}" });
            if (!configAttr.Values.Select(v => v.Value).Contains(attr.Value))
                return BadRequest(new ProblemDetails { Title = "Bad Request", Detail = $"Invalid attribute value: {attr.Value}" });
        }

        foreach (var pair in attrUpdate.Attributes)
        {
            var existingAttr = player.Attributes.FirstOrDefault(a => a.Name == pair.Key);
            if (existingAttr != null)
            {
                existingAttr.Value = pair.Value;
            }
            else
            {
                player.Attributes.Add(new Db.PlayerAttribute()
                {
                    Player = player,
                    Name = pair.Key,
                    Value = pair.Value
                });
            }
        }
        dbContext.SaveChanges();

        var _ = mediator.Publish(new PlayerUpdateNotification
        {
            DbPlayer = player
        });

        return Ok();
    }


    [HttpDelete]
    [Route("/api/players/current")]
    [Authorize(Policy = Constants.Policies.Player)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> DeleteCurrentPlayer()
    {
        var loginType = User.FindFirstValue(Constants.Claims.LoginType)!;
        var playerId = Guid.Parse(User.FindFirstValue(OpenIddictConstants.Claims.Subject)!);

        if (loginType != Constants.LoginTypes.Federation)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = "Can't delete your account with a token obtained through api key authentication."
            });
        }

        await DeletePlayerById(playerId);

        logger.LogInformation("Player {PlayerId} deleted their own account", playerId);

        return SignOut();
    }

    [HttpDelete]
    [Route("/api/players/{id:guid}")]
    [Authorize(Policy = Constants.Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeletePlayer([FromRoute] Guid id)
    {
        var callerId = Guid.Parse(User.FindFirstValue(OpenIddictConstants.Claims.Subject)!);
        if (callerId == id)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = "You can't delete yourself with this endpoint. Use the current player endpoint instead."
            });
        }

        if (!await DeletePlayerById(id))
            return NotFound();

        var subject = id.ToString();
        await tokenManager.RevokeBySubjectAsync(subject, CancellationToken.None);
        await authorizationManager.RevokeBySubjectAsync(subject, CancellationToken.None);
        await webSocketService.DowngradePlayerConnections(id);

        logger.LogInformation("Player {PlayerId} was deleted by admin {AdminId}", id, callerId);
        return NoContent();
    }

    private async Task<bool> DeletePlayerById(Guid playerId)
    {
        try
        {
            await challengeInstanceService.DeleteChallengeInstance(playerId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete challenge instance of deleted player {PlayerId}", playerId);
        }

        var player = dbContext.Players
            .FirstOrDefault(p => p.Id == playerId);
        if (player == null)
            return false;
        dbContext.Players.Remove(player);
        dbContext.SaveChanges();

        var _ = mediator.Publish(new PlayerDeleteNotification
        {
            PlayerId = player.Id,
        });

        if (player.TeamId != null)
        {
            // Also send a team update if the player was part of a team
            var dbTeam = dbContext.Teams
                .Include(t => t.Players)
                .Single(t => t.Id == player.TeamId);
            var __ = mediator.Publish(new TeamUpdateNotification
            {
                Team = new Models.Team
                {
                    Id = dbTeam.Id,
                    Name = dbTeam.Name,
                    Players = dbTeam.Players
                        .Select(p => p.Id)
                        .ToList(),
                }
            });
        }

        metrics.PlayerDeleted();
        return true;
    }

    [HttpDelete]
    [Route("/api/players/current/api-key")]
    [Authorize(Policy = Constants.Policies.Player)]
    [ProducesResponseType(typeof(string), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public ActionResult<string> ResetApiKey()
    {
        var loginType = User.FindFirstValue(Constants.Claims.LoginType)!;

        if (loginType != Constants.LoginTypes.Federation)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = "Can't reset api key with a token obtained through api key authentication.",
            });
        }

        var playerId = Guid.Parse(User.FindFirstValue(OpenIddictConstants.Claims.Subject)!);
        var newApiKey = RandomNumberGenerator.GetHexString(64, true);
        var apiKeyHash = Helpers.GetApiKeyHash(newApiKey, playerId);

        var player = dbContext.Players.Single(p => p.Id == playerId);
        player.ApiKeyPlaceholder = newApiKey[..4] + new string('*', 10);
        player.ApiKeyHash = apiKeyHash;
        dbContext.SaveChanges();

        return Ok(newApiKey);
    }

    public class BanRequest
    {
        [JsonPropertyName("reason")]
        [MaxLength(1024)]
        public string? Reason { get; set; }
    }

    [HttpPost]
    [Route("/api/players/{id:guid}/ban")]
    [Authorize(Policy = Constants.Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> BanPlayer([FromRoute] Guid id, [FromBody] BanRequest? request,
        CancellationToken cancel)
    {
        var callerId = Guid.Parse(User.FindFirstValue(OpenIddictConstants.Claims.Subject)!);
        if (callerId == id)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = "You can't ban yourself."
            });
        }

        var player = await dbContext.Players.SingleOrDefaultAsync(p => p.Id == id, cancel);
        if (player == null)
            return NotFound();

        player.IsBanned = true;
        player.BannedAt = DateTime.UtcNow;
        player.BanReason = request?.Reason;
        await dbContext.SaveChangesAsync(CancellationToken.None);

        var subject = id.ToString();
        var revokedTokens = await tokenManager.RevokeBySubjectAsync(subject, CancellationToken.None);
        var revokedAuthorizations = await authorizationManager.RevokeBySubjectAsync(subject, CancellationToken.None);

        // Stop the running challenge instance
        try
        {
            await challengeInstanceService.DeleteChallengeInstance(id, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to delete challenge instance of banned player {PlayerId}", id);
        }

        await webSocketService.DowngradePlayerConnections(id);

        logger.LogInformation("Player {PlayerId} was banned by {AdminId}", id, callerId);
        return NoContent();
    }

    [HttpDelete]
    [Route("/api/players/{id:guid}/ban")]
    [Authorize(Policy = Constants.Policies.Admin)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> UnbanPlayer([FromRoute] Guid id, CancellationToken cancel)
    {
        var callerId = Guid.Parse(User.FindFirstValue(OpenIddictConstants.Claims.Subject)!);
        if (callerId == id)
        {
            return BadRequest(new ProblemDetails
            {
                Title = "Bad Request",
                Detail = "You can't unban yourself."
            });
        }

        var player = await dbContext.Players.SingleOrDefaultAsync(p => p.Id == id, cancel);
        if (player == null)
            return NotFound();

        player.IsBanned = false;
        player.BannedAt = null;
        player.BanReason = null;
        await dbContext.SaveChangesAsync(cancel);

        logger.LogInformation("Player {PlayerId} was unbanned by {AdminId}", id, callerId);
        return NoContent();
    }

    internal static HashSet<string> GetPublicCustomAttributeNames(CtfConfig ctfConfig)
    {
        return ctfConfig.PlayerAttributes?
            .Where(a => a.Public)
            .Select(a => a.Name)
            .ToHashSet() ?? [];
    }

    internal static Player ToModelPlayer(Db.Player player, HashSet<string> publicCustomAttributeNames)
    {
        return new Player
        {
            Id = player.Id,
            Name = player.Name,
            Attributes = player.Attributes
                .Where(a => publicCustomAttributeNames.Contains(a.Name))
                .ToDictionary(a => a.Name, a => a.Value),
        };
    }
}