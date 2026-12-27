using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using SyncUpRocks.Api.Caches;
using SyncUpRocks.Api.Security;
using SyncUpRocks.Api.Services;
using SyncUpRocks.Data.Access.Quotas;
using SyncUpRocks.Types;
using System.Threading.Channels;

namespace SyncUpRocks.Api.Controllers.User;

/// <summary>
/// TODO: Replace this - with better, safer methds. As well as backed by postgresql datalayer
/// </summary>
[Authorize]
[ApiController]
[Route("api/musician/jam")]
public class UserJamController(
    ILogger<UserJamController> _logger,
    UserMappingCache _userMappingCache,
    QuotaLimits _quotaLimits,
    JamTicketService _jamTickets) : ControllerBase
{
    private const string ChannelClosingErrorCode = "CHANNEL_CLOSING";
    public record MessageBody(
        string Type,
        JsonNode Value
    );

    /// <summary>
    /// For simplicity right now - keeping same contract between send/receive. On send though, from userid/name is overriden
    /// </summary>
    /// <param name="ToUserId"></param>
    /// <param name="FromUserId"></param>
    /// <param name="FromUsername"></param>
    /// <param name="SentUtc"></param>
    /// <param name="MessageData"></param>
    public record MessageItemRequest(
        string FromUserConnectionIdentifier,
        Guid ToUserId,
        string ToUserConnectionIdentifier,
        long SentUtc,
        MessageBody MessageData
    );

    public record MessageItem(
        Guid ToUserId,
        string ToUserConnectionIdentifier,
        Guid FromUserId,
        string FromUserConnectionIdentifier,
        string FromUsername,
        long SentUtc,
        MessageBody MessageData
    );

    /// <summary>
    /// Event pushed over a jam SSE stream. <see cref="EventType"/> becomes the SSE event name:
    /// `message` for peer messages, `ready`/`host-changed` for channel state snapshots. <see cref="Data"/> is the
    /// already-serialized SSE payload so it is produced once, not once per stream/connection.
    /// </summary>
    public record JamChannelEvent(string EventType, string Data);

    // Each channel has a queue of events for each connection. This is a simple in-memory queue for now, but will be replaced with a more robust solution in the future.
    private static ConcurrentDictionary<string, ConcurrentDictionary<string, Channel<JamChannelEvent>>> _channelMessages = new();

    private static string ConnectionKey(string userId, string connectionIdentifier) => $"{userId}:{connectionIdentifier}";

    private static ChannelReader<JamChannelEvent> RegisterUser(string channelIdentifier, string userId, string connectionIdentifier)
    {
        var jamConnections = _channelMessages.GetOrAdd(channelIdentifier, static _ => new ConcurrentDictionary<string, Channel<JamChannelEvent>>());

        var channel = Channel.CreateBounded<JamChannelEvent>(new BoundedChannelOptions(100)
        {
            SingleWriter = false,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        jamConnections[ConnectionKey(userId, connectionIdentifier)] = channel;
        return channel.Reader;
    }

    /// <summary>
    /// True when this connection currently has an SSE listener registered for the channel. A periodic state
    /// broadcast detects half-open connections when the write fails; it does not prove the browser still has a
    /// WebRTC peer connection.
    /// </summary>
    private static bool IsConnectionRegistered(string channelIdentifier, string userId, string connectionIdentifier)
    {
        return _channelMessages.TryGetValue(channelIdentifier, out var jamConnections)
            && jamConnections.ContainsKey(ConnectionKey(userId, connectionIdentifier));
    }

    public void UnregisterUser(string channelIdentifier, string userId, string connectionIdentifier)
    {
        if (!_channelMessages.TryGetValue(channelIdentifier, out var jamConnections))
            return;

        if (jamConnections.TryRemove(ConnectionKey(userId, connectionIdentifier), out var channel))
            channel.Writer.Complete();
    }

    public bool PushMessage(string channelIdentifier, string userId, string connectionIdentifier, MessageItem message)
    {
        if (!_channelMessages.TryGetValue(channelIdentifier, out var jamConnections))
            return false;

        if (jamConnections.TryGetValue(ConnectionKey(userId, connectionIdentifier), out var channel))
            return channel.Writer.TryWrite(new JamChannelEvent("message", JsonSerializer.Serialize(message)));

        return false; // User is not connected/listening right now
    }

    /// <summary>
    /// Push a system event (channel state, not a peer message) to every live connection in the channel.
    /// The payload is serialized once and the same event instance is queued for every connection.
    /// </summary>
    private static void BroadcastSystemEvent(string channelIdentifier, string eventType, JsonNode data)
    {
        if (!_channelMessages.TryGetValue(channelIdentifier, out var jamConnections))
            return;

        var evt = new JamChannelEvent(eventType, data.ToJsonString());
        foreach (var connection in jamConnections.Values)
            connection.Writer.TryWrite(evt);
    }

    /// <summary>
    /// Broadcast a safe channel-state snapshot to every registered connection. Called on a timer so idle SSE
    /// streams stay alive and dead connections fail their next write.
    /// </summary>
    public static int BroadcastChannelStates(Func<JamChannelDetail, JamTicket?> ticketFactory)
    {
        var sent = 0;
        foreach (var (_, channels) in _channels)
        {
            lock (channels)
            {
                foreach (var channel in channels)
                {
                    if (channel.IsClosing) continue;

                    BroadcastSystemEvent(channel.Identifier, "state", ChannelStateSnapshot(channel, ticketFactory(channel)));
                    sent++;
                }
            }
        }

        return sent;
    }

    /// <summary>
    /// Reap channels whose host SSE has been missing past the grace window, and remove closing tombstones
    /// after their retention period. Must be called from a single maintenance loop.
    /// </summary>
    public static int ReapLostHosts(DateTimeOffset now, TimeSpan grace, TimeSpan tombstone)
    {
        var nowUtc = now.ToUnixTimeSeconds();
        var terminated = 0;

        foreach (var (_, channels) in _channels)
        {
            lock (channels)
            {
                channels.RemoveAll(c =>
                    c.IsClosing
                    && c.ClosingSinceUtc is { } closingSince
                    && nowUtc - closingSince >= tombstone.TotalSeconds);

                foreach (var channel in channels)
                {
                    if (channel.IsClosing) continue;

                    var hostLive = channel.HostUser is Guid hostUser
                        && IsConnectionRegistered(channel.Identifier, hostUser.ToString(), channel.ConnectionIdentifier);

                    if (hostLive)
                    {
                        channel.MissingHostConnectionIdentifier = null;
                        channel.HostMissingSinceUtc = null;
                        continue;
                    }

                    if (channel.HostMissingSinceUtc is null
                        || channel.MissingHostConnectionIdentifier != channel.ConnectionIdentifier)
                    {
                        channel.MissingHostConnectionIdentifier = channel.ConnectionIdentifier;
                        channel.HostMissingSinceUtc = nowUtc;
                        continue;
                    }

                    if (nowUtc - channel.HostMissingSinceUtc.Value < grace.TotalSeconds)
                        continue;

                    CloseChannel(channel, nowUtc, "host-lost");
                    terminated++;
                }
            }
        }

        return terminated;
    }

    /// <summary>
    /// Mark a channel closing, notify existing subscribers, and release their queues. The channel stays in the
    /// owner's list as a tombstone so late joins/SSE attempts get a clear closing response until the TTL expires.
    /// Caller must hold the owner channel-list lock.
    /// </summary>
    private static void CloseChannel(JamChannelDetail channel, long nowUtc, string reason)
    {
        if (channel.IsClosing) return;

        channel.IsClosing = true;
        channel.ClosingSinceUtc = nowUtc;
        channel.MissingHostConnectionIdentifier = null;
        channel.HostMissingSinceUtc = null;

        BroadcastSystemEvent(channel.Identifier, "host-ended", new JsonObject
        {
            ["channelIdentifier"] = channel.Identifier,
            ["hostUser"] = channel.HostUser?.ToString(),
            ["hostConnectionIdentifier"] = channel.ConnectionIdentifier,
            ["ownershipEpoch"] = channel.OwnershipEpoch,
            ["reason"] = reason
        });

        if (_channelMessages.TryRemove(channel.Identifier, out var connections))
        {
            foreach (var connection in connections.Values)
                connection.Writer.TryComplete();
        }
    }

    private static JsonObject ChannelStateSnapshot(JamChannelDetail channel, JamTicket? ticket) => new()
    {
        ["channelIdentifier"] = channel.Identifier,
        ["hostUser"] = channel.HostUser?.ToString(),
        ["hostConnectionIdentifier"] = channel.ConnectionIdentifier,
        ["ownershipEpoch"] = channel.OwnershipEpoch,
        // Refreshed every broadcast so the host always holds a current, jam-scoped, read-only grant.
        ["jamTicket"] = ticket?.Token,
        ["jamTicketExpiresAtUtc"] = ticket?.ExpiresAtUtc.ToUnixTimeMilliseconds()
    };

    private static JamChannelDetail? findChannelByIdentifier(string channelIdentifier)
    {
        foreach (var channel in _channels)
        {
            lock (channel.Value)
            {
                var foundChannel = channel.Value.FirstOrDefault(c => c.Identifier == channelIdentifier);
                if (foundChannel != null)
                    return foundChannel;
            }
        }
        return null;
    }

    /// <summary>The quota subject for the calling account; null when the account row is missing.</summary>
    private async Task<QuotaSubject?> CurrentSubject(Guid externalUserId, CancellationToken cancellationToken)
    {
        var account = await _userMappingCache.FindUserFromExternalGuid(externalUserId, cancellationToken);
        return account is null ? null : QuotaSubject.Musician(account.Id);
    }

    [HttpPost("message/send/{channelIdentifier}")]
    public async Task<ActionResult<ApiResponseDefault>> SendMessages(string channelIdentifier, [FromBody] MessageItemRequest data, CancellationToken token)
    {
        var sender = this.GetApiPrincipal();
        _logger.LogInformation(
            "Received jam message {MessageType} from user {FromUserId}, connection {FromConnectionIdentifier}, for user {ToUserId}, connection {ToConnectionIdentifier}, in channel {ChannelIdentifier}.",
            data.MessageData.Type,
            sender.UserId,
            data.FromUserConnectionIdentifier,
            data.ToUserId,
            data.ToUserConnectionIdentifier,
            channelIdentifier);

        if (await _userMappingCache.FindUserFromExternalGuid(data.ToUserId, token) == null)
        {
            _logger.LogWarning("Rejected jam message: recipient user {ToUserId} was not found.", data.ToUserId);
            return BadRequest(new ApiResponseDefault(false, "No 'to' User Found"));
        }

        var channel = findChannelByIdentifier(channelIdentifier);
        if (channel == null)
        {
            _logger.LogWarning("Rejected jam message for unknown channel {ChannelIdentifier}.", channelIdentifier);
            return BadRequest(new ApiResponseBase<MessageItem[]>(false, null, "No Channel"));
        }

        if (channel.HostUser is not Guid hostUserId)
            return BadRequest(new ApiResponseBase<MessageItem[]>(false, null, "No Channel"));

        lock (getChannelsList(hostUserId))
        {
            if (channel.IsClosing)
                return StatusCode(StatusCodes.Status410Gone,
                    new ApiResponseDefault(false, "This jam is ending.", ChannelClosingErrorCode));
        }

        // FUTURE: Examine message type/data/size.

        var storedMessage = new MessageItem(
            data.ToUserId,
            data.ToUserConnectionIdentifier,
            sender.UserId,
            data.FromUserConnectionIdentifier,
            sender.UserProfileName,
            data.SentUtc,
            data.MessageData);

        var delivered = PushMessage(channelIdentifier, data.ToUserId.ToString(), data.ToUserConnectionIdentifier, storedMessage);
        if (delivered)
        {
            _logger.LogDebug(
                "Queued jam message {MessageType} for user {ToUserId} in channel {ChannelIdentifier}.",
                data.MessageData.Type,
                data.ToUserId,
                channelIdentifier);
        }
        else
        {
            _logger.LogWarning(
                "Could not deliver jam message {MessageType} to user {ToUserId} in channel {ChannelIdentifier}: no SSE listener is registered.",
                data.MessageData.Type,
                data.ToUserId,
                channelIdentifier);
        }

        return new ApiResponseDefault();
    }

    // FUTURE: Add to DB
    private static ConcurrentDictionary<Guid, List<JamChannelDetail>> _channels = new();

    public static List<JamChannelDetail> getChannelsList(Guid user)
    {
        return _channels.GetOrAdd(user, []);
    }

    public record JamChannelDetail(
        string FriendlyName,
        string Code
    )
    {
        public string TierName { get; set; } = TierLimitsOptions.DefaultTierName;
        public int ClientsPerJam { get; set; }
        /// <summary>
        /// Connection currently holding host ownership for this channel. Signals from guests target this connection.
        /// </summary>
        public string ConnectionIdentifier { get; set; } = "";
        public string Identifier { get; set; } = "";
        public Guid? HostUser { get; set; }
        public string HostUserName { get; set; } = "";
        public long? Timestamp { get; set; }
        /// <summary>
        /// Incremented every time host ownership moves to a different connection. Clients ignore older epochs.
        /// </summary>
        public int OwnershipEpoch { get; set; }
        public bool IsClosing { get; set; }
        public long? ClosingSinceUtc { get; set; }
        public string? MissingHostConnectionIdentifier { get; set; }
        public long? HostMissingSinceUtc { get; set; }
        /// <summary>
        /// Short-lived read-only grant for this channel's host library. Only set on participant copies and state
        /// snapshots, never on the stored channel.
        /// </summary>
        public string? JamTicket { get; set; }
        public long? JamTicketExpiresAtUtc { get; set; }
    };

    public record JamChannelDetailCreate(
        [Required]
        string ConnectionIdentifier,
        [Required]
        [StringLength(20, MinimumLength = 5, ErrorMessage = "Friendly Name must be between 1 and 50 characters.")]
        [RegularExpression("^[a-zA-Z0-9'?., ]+$", ErrorMessage = "Friendly Name must be alphanumeric and can include spaces, apostrophes, question marks, and commas.")]
        string FriendlyName,
        [Required]
        [StringLength(10, MinimumLength = 4, ErrorMessage = "Code must be between 4 and 10 characters.")]
        [RegularExpression("^[a-zA-Z0-9]+$", ErrorMessage = "Code must be alphanumeric.")]
        string Code
    );

    [HttpPost("channel/join/{channelIdentifier}/{code}/{connectionIdentifier}")]
    public async Task<ActionResult<ApiResponseBase<JamChannelDetail>>> JoinChannel([Required] string channelIdentifier, [Required] string code, [Required] string connectionIdentifier, CancellationToken cancellationToken, string profileName = "")
    {
        var user = this.GetApiPrincipal();

        // FUTURE: Join this user and connection to the channel. For now, just return channel details if code is correct.

        var channel = findChannelByIdentifier(channelIdentifier);
        if (channel == null)
            return NotFound(new ApiResponseBase<JamChannelDetail>(false, null, "No Channel"));

        // The host user can join without a code, but other users must provide the correct code to join.
        if (channel.HostUser != user.UserId && channel.Code != code)
            return BadRequest(new ApiResponseBase<JamChannelDetail>(false, null, "Invalid Code"));

        if (channel.HostUser is not Guid hostUserId)
            return BadRequest(new ApiResponseBase<JamChannelDetail>(false, null, "No Channel"));

        var userChannels = getChannelsList(hostUserId);

        if (channel.HostUser != user.UserId)
        {
            // Non-owner: plain player join. Ownership is never touched.
            lock (userChannels)
            {
                if (channel.IsClosing)
                    return ChannelClosingResult();

                return new ApiResponseBase<JamChannelDetail>(true, CloneForParticipant(channel, channel.Code, IssueTicket(channel)));
            }
        }

        // Owner account. Membership alone decides: if the current owner connection has no live SSE listener this join
        // takes ownership (host rejoin, or take-over after the host was lost); if it is still live the caller is
        // delegated and ownership stays put. Nothing is ever forced - host migration is cooperative (see #7).
        var subject = await CurrentSubject(user.UserId, cancellationToken);
        if (subject is null)
            return Unauthorized(new ApiResponseBase<JamChannelDetail>(false, null, "Invalid User"));

        var tierName = await _quotaLimits.GetTierName(subject.Value, cancellationToken);
        var limits = await _quotaLimits.GetLimits(subject.Value, cancellationToken);
        JamChannelDetail view;
        var ownershipChanged = false;

        lock (userChannels)
        {
            if (channel.IsClosing)
                return ChannelClosingResult();

            channel.TierName = tierName;
            channel.ClientsPerJam = limits.ClientsPerJam;
            channel.MissingHostConnectionIdentifier = null;
            channel.HostMissingSinceUtc = null;

            if (channel.ConnectionIdentifier != connectionIdentifier)
            {
                var previousOwnerConnection = channel.ConnectionIdentifier;
                var ownerConnectionLive = IsConnectionRegistered(channelIdentifier, user.UserId.ToString(), previousOwnerConnection);

                if (ownerConnectionLive)
                {
                    _logger.LogInformation(
                        "Owner-account join for channel {ChannelIdentifier} from connection {ConnectionIdentifier} delegated to guest: owner connection {OwnerConnectionIdentifier} is still live.",
                        channelIdentifier, connectionIdentifier, previousOwnerConnection);
                }
                else
                {
                    channel.ConnectionIdentifier = connectionIdentifier;
                    channel.OwnershipEpoch++;
                    ownershipChanged = true;
                    _logger.LogInformation(
                        "Owner connection for channel {ChannelIdentifier} moved from {PreviousConnectionIdentifier} to {ConnectionIdentifier} (epoch {OwnershipEpoch}).",
                        channelIdentifier, previousOwnerConnection, connectionIdentifier, channel.OwnershipEpoch);
                }
            }

            view = CloneForParticipant(channel, channel.Code, IssueTicket(channel));
        }

        if (ownershipChanged)
        {
            BroadcastSystemEvent(channelIdentifier, "host-changed", new JsonObject
            {
                ["hostUser"] = channel.HostUser?.ToString(),
                ["hostConnectionIdentifier"] = channel.ConnectionIdentifier,
                ["ownershipEpoch"] = channel.OwnershipEpoch,
                ["reason"] = "host-rejoined",
                ["jamTicket"] = IssueTicket(channel)?.Token
            });
        }

        return new ApiResponseBase<JamChannelDetail>(true, view);
    }

    private ActionResult<ApiResponseBase<JamChannelDetail>> ChannelClosingResult() =>
        StatusCode(StatusCodes.Status410Gone,
            new ApiResponseBase<JamChannelDetail>(false, null, "This jam is ending. Return to the join menu.", ChannelClosingErrorCode));

    /// <summary>
    /// Copy of a channel as returned to one caller: carries the code only when the caller is allowed to see it and
    /// never leaks a reference to the stored (mutable) channel. Roles are a client-side concept - the API reports
    /// only ownership facts (hostUser, owner connection, epoch).
    /// </summary>
    private static JamChannelDetail CloneForParticipant(JamChannelDetail channel, string code, JamTicket? ticket)
    {
        return new JamChannelDetail(channel.FriendlyName, code)
        {
            TierName = channel.TierName,
            ClientsPerJam = channel.ClientsPerJam,
            ConnectionIdentifier = channel.ConnectionIdentifier,
            Identifier = channel.Identifier,
            HostUser = channel.HostUser,
            HostUserName = channel.HostUserName,
            Timestamp = channel.Timestamp,
            OwnershipEpoch = channel.OwnershipEpoch,
            JamTicket = ticket?.Token,
            JamTicketExpiresAtUtc = ticket?.ExpiresAtUtc.ToUnixTimeMilliseconds()
        };
    }

    /// <summary>
    /// Mint a jam-scoped read-only grant for the channel's current owner connection. Null when no signing key is
    /// configured - shared reads then fail closed.
    /// </summary>
    private JamTicket? IssueTicket(JamChannelDetail channel)
    {
        var hostUser = channel.HostUser ?? this.GetApiPrincipal().UserId;
        return _jamTickets.Issue(hostUser, channel.Identifier, channel.ConnectionIdentifier, channel.OwnershipEpoch);
    }

    [HttpGet("channel/join/{channelIdentifier}/{code}/{connectionIdentifier}/events")]
    public IResult StreamNotifications(string channelIdentifier, string code, string connectionIdentifier, CancellationToken cancellationToken)
    {
        var user = this.GetApiPrincipal();
        var channel = findChannelByIdentifier(channelIdentifier);
        if (channel == null)
            return Results.Json(new ApiResponseBase<object>(false, null, "No Channel"), statusCode: StatusCodes.Status404NotFound);

        if (channel.HostUser != user.UserId && channel.Code != code)
            return Results.Json(new ApiResponseBase<object>(false, null, "Invalid Code"), statusCode: StatusCodes.Status403Forbidden);

        if (channel.HostUser is not Guid hostUserId)
            return Results.Json(new ApiResponseBase<object>(false, null, "No Channel"), statusCode: StatusCodes.Status404NotFound);

        var userChannels = getChannelsList(hostUserId);
        ChannelReader<JamChannelEvent> reader;

        lock (userChannels)
        {
            if (channel.IsClosing)
                return Results.StatusCode(StatusCodes.Status204NoContent);

            reader = RegisterUser(channelIdentifier, user.UserId.ToString(), connectionIdentifier);
        }

        var userId = user.UserId.ToString();

        // Define an async stream using IAsyncEnumerable and SseItem
        async IAsyncEnumerable<SseItem<string>> ProduceEvents([EnumeratorCancellation] CancellationToken ct)
        {
            _logger.LogInformation(
                "SSE listener registered for user {UserId}, connection {ConnectionIdentifier}, channel {ChannelIdentifier}.",
                userId,
                connectionIdentifier,
                channelIdentifier);

            try
            {
                // Flush the SSE response immediately so clients can observe `open` before the first peer message.
                // The snapshot also tells the caller who the current host is (and whether that is them).
                yield return new SseItem<string>(
                    data: ChannelStateSnapshot(channel, IssueTicket(channel)).ToJsonString(),
                    eventType: "ready"
                );

                // Await items as they are pushed by other callers!
                // This blocks efficiently without CPU overhead until data arrives.
                await foreach (var evt in reader.ReadAllAsync(ct))
                {
                    _logger.LogTrace(
                        "Sending SSE event {EventType} to connection {ConnectionIdentifier} on channel {ChannelIdentifier}.",
                        evt.EventType,
                        connectionIdentifier,
                        channelIdentifier);

                    yield return new SseItem<string>(
                        data: evt.Data,
                        eventType: evt.EventType
                    );
                }
            }
            finally
            {
                // Ensure cleanup when the client disconnects or tab closes
                UnregisterUser(channelIdentifier, userId, connectionIdentifier);
                _logger.LogInformation(
                    "SSE listener unregistered for user {UserId}, connection {ConnectionIdentifier}, channel {ChannelIdentifier}. Cancellation requested: {CancellationRequested}.",
                    userId,
                    connectionIdentifier,
                    channelIdentifier,
                    ct.IsCancellationRequested);
            }
        }

        // Return the native .NET 10 ServerSentEvents result from the controller
        return TypedResults.ServerSentEvents(ProduceEvents(cancellationToken));
    }

    [HttpPost("channel/create")]
    public async Task<ActionResult<ApiResponseBase<JamChannelDetail>>> CreateChannel([FromBody] JamChannelDetailCreate create, CancellationToken cancellationToken)
    {
        var user = this.GetApiPrincipal();

        var subject = await CurrentSubject(user.UserId, cancellationToken);
        if (subject is null)
            return Unauthorized(new ApiResponseBase<JamChannelDetail>(false, null, "Invalid User"));

        var tierName = await _quotaLimits.GetTierName(subject.Value, cancellationToken);
        var limits = await _quotaLimits.GetLimits(subject.Value, cancellationToken);

        var userChannels = getChannelsList(user.UserId);
        lock (userChannels)
        {
            // If user already has a channel with the same friendly name, return that channel instead of creating a new one.
            var existingChannel = userChannels.FirstOrDefault(c =>
                !c.IsClosing
                && c.FriendlyName.Equals(create.FriendlyName, StringComparison.CurrentCultureIgnoreCase));
            if (existingChannel != null)
                return BadRequest(new ApiResponseBase<JamChannelDetail>(false, null, "Channel Name Already Exists"));

            if (!limits.CanCreateJamSession(userChannels.Count(c => !c.IsClosing)))
            {
                return Conflict(QuotaExceeded<JamChannelDetail>(
                    $"Your tier allows {limits.ActiveJamSessions} active jam session(s) per account. End an existing jam before creating another."));
            }

            var detail = new JamChannelDetail(
                FriendlyName: create.FriendlyName,
                Code: create.Code
            )
            {
                ConnectionIdentifier = create.ConnectionIdentifier,
                Identifier = Guid.NewGuid().ToString(),
                HostUser = user.UserId,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                TierName = tierName,
                ClientsPerJam = limits.ClientsPerJam
            };

            userChannels.Add(detail);

            return new ApiResponseBase<JamChannelDetail>(true, CloneForParticipant(detail, detail.Code, IssueTicket(detail)));
        }
    }

    [HttpDelete("channel/delete/{identifier}")]
    public ActionResult<ApiResponseDefault> DeleteChannel([Required] string identifier)
    {
        var user = this.GetApiPrincipal();

        var channel = findChannelByIdentifier(identifier);
        if (channel == null || channel.HostUser != user.UserId)
        {
            _logger.LogWarning("User {UserId} attempted to delete channel {ChannelIdentifier} but was null or not the host.", user.UserId, identifier);
            return new ApiResponseDefault();
        }

        var userChannels = getChannelsList(user.UserId);
        lock (userChannels)
        {
            if (!channel.IsClosing)
            {
                CloseChannel(channel, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "host-ended");
                _logger.LogInformation("User {UserId} closed channel {ChannelIdentifier}.", user.UserId, identifier);
            }
        }

        return new ApiResponseDefault();
    }

    /// <summary>
    /// Get Channel List of current user, and other users channels (without the code)
    /// </summary>
    [HttpGet("channel")]
    public async Task<ActionResult<ApiResponseBase<JamChannelDetail[]>>> GetChannels()
    {
        var user = this.GetApiPrincipal();

        var usernameLookup = new Dictionary<Guid, string>();

        var allChannels = new List<JamChannelDetail>();
        foreach(var channel in _channels)
        {
            usernameLookup[channel.Key] = (await _userMappingCache.FindUserFromExternalGuid(channel.Key))?.Username ?? "Unknown User";

            lock(channel.Value)
            {
                // Filter out Code for other users - so they can't see the channel code
                allChannels.AddRange(channel.Value
                    .Where(c => !c.IsClosing)
                    .Select(c => new JamChannelDetail(c.FriendlyName, channel.Key == user.UserId ? c.Code : "")
                    {
                        Identifier = c.Identifier,
                        ConnectionIdentifier = c.ConnectionIdentifier,
                        OwnershipEpoch = c.OwnershipEpoch,
                        HostUser = c.HostUser,
                        Timestamp = c.Timestamp,
                        HostUserName = c.HostUser is Guid hostUser && usernameLookup.TryGetValue(hostUser, out var userName)
                            ? userName
                            : "Unknown User",
                        TierName = c.TierName,
                        ClientsPerJam = c.ClientsPerJam
                    }));
            }
        }

        return new ApiResponseBase<JamChannelDetail[]>(true, [.. allChannels]);
    }

    /// <summary>
    /// DEBUG ONLY: unauthenticated snapshot of the in-memory jam state. This exists to diagnose local
    /// channel-list/host-liveness issues and is compiled out of Release builds.
    /// </summary>
#if DEBUG
    [AllowAnonymous]
    [HttpGet("debug/static-state")]
    public ActionResult<object> GetStaticState()
    {
        var nowUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var channels = _channels
            .Select(owner =>
            {
                lock (owner.Value)
                {
                    return new
                    {
                        ownerUserId = owner.Key,
                        channels = owner.Value.Select(channel => new
                        {
                            channel.FriendlyName,
                            channel.TierName,
                            channel.ClientsPerJam,
                            channel.ConnectionIdentifier,
                            channel.Identifier,
                            channel.HostUser,
                            channel.HostUserName,
                            channel.Timestamp,
                            channel.OwnershipEpoch,
                            channel.IsClosing,
                            channel.ClosingSinceUtc,
                            channel.MissingHostConnectionIdentifier,
                            channel.HostMissingSinceUtc,
                            hostSseRegistered = channel.HostUser is Guid hostUser
                                && IsConnectionRegistered(channel.Identifier, hostUser.ToString(), channel.ConnectionIdentifier)
                        }).ToArray()
                    };
                }
            })
            .ToArray();

        var messageChannels = _channelMessages
            .Select(channel => new
            {
                channelIdentifier = channel.Key,
                connections = channel.Value.Select(connection => new
                {
                    key = connection.Key,
                    readerCanCount = connection.Value.Reader.CanCount,
                    readerCount = connection.Value.Reader.CanCount ? connection.Value.Reader.Count : 0
                }).ToArray()
            })
            .ToArray();

        return new
        {
            nowUtc,
            ownerCount = _channels.Count,
            channelCount = channels.Sum(owner => owner.channels.Length),
            channels,
            messageChannelCount = _channelMessages.Count,
            messageChannels
        };
    }
#endif

    private static ApiResponseBase<T> QuotaExceeded<T>(string message) =>
        new(false, default, message, QuotaExceededException.ErrorCode);
}
