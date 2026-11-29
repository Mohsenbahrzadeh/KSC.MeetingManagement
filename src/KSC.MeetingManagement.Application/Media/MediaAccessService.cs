using KSC.MeetingManagement.Application.Identity;
using KSC.MeetingManagement.Application.Meetings;
using KSC.MeetingManagement.Application.Participants;
using KSC.MeetingManagement.Application.Tenants;
using KSC.MeetingManagement.Domain.Meetings;
using KSC.MeetingManagement.Domain.Identity;

namespace KSC.MeetingManagement.Application.Media;

public enum MediaJoinOutcome
{
    Granted = 0,
    MeetingNotFound,
    NotAllowed,
    NotOnline,
    NotOpen,
    NotConfigured,

    /// <summary>The person asked to enter and is waiting for the host; ask again shortly.</summary>
    Waiting,
}

public sealed record MediaJoinResult(MediaJoinOutcome Outcome, MediaToken? Token = null)
{
    public bool Granted => Outcome == MediaJoinOutcome.Granted;
}

/// <summary>
/// Decides who may enter a meeting's room and with which capabilities, then asks the token service to sign exactly that.
/// A token is never issued unless every check passes; the room name is derived here, never taken from the caller.
/// </summary>
public sealed class MediaAccessService(
    IMeetingRepository meetings,
    IParticipantRepository participants,
    Committees.ICommitteeRepository committees,
    IRoomEntryRepository entries,
    IMediaTokenService tokens,
    MediaOptions options,
    ITenantContext tenant,
    IMembershipStore memberships,
    ICurrentUser user,
    TimeProvider clock)
{
    /// <summary>Room name for a meeting. Includes the tenant so rooms of different organisations can never collide.</summary>
    public static string RoomName(Guid tenantId, Guid meetingId) => $"ksc-{tenantId:N}-{meetingId:N}";

    private static MediaJoinResult Counted(MediaJoinResult result)
    {
        Telemetry.KscTelemetry.RoomJoins.Add(1, new KeyValuePair<string, object?>("outcome", result.Outcome.ToString()));
        return result;
    }

    /// <summary>An authenticated organisation member joins: the organizer as host, an invited internal participant as participant.</summary>
    public async Task<MediaJoinResult> JoinAsync(Guid meetingId, string? displayName, CancellationToken cancellationToken) =>
        Counted(await JoinCoreAsync(meetingId, displayName, cancellationToken));

    private async Task<MediaJoinResult> JoinCoreAsync(Guid meetingId, string? displayName, CancellationToken cancellationToken)
    {
        if (await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
        {
            return new MediaJoinResult(MediaJoinOutcome.MeetingNotFound);
        }

        var userId = user.RequiredUserId;
        MediaRole? role = null;
        var isRoomManager = meeting.OrganizerId == userId || await IsRoomSecretaryOrCommitteeOfficerAsync(meeting, userId, cancellationToken);
        var roomManagerIdentities = await RoomManagerIdentitiesAsync(meeting, cancellationToken);
        if (meeting.OrganizerId == userId)
        {
            role = MediaRole.Host;
        }
        else if (isRoomManager)
        {
            role = MediaRole.RoomManager;
        }
        else
        {
            var invited = (await participants.ListAsync(meetingId, cancellationToken))
                .Any(p => p.UserId == userId && p.Status is InvitationStatus.Invited or InvitationStatus.Accepted);
            if (invited)
            {
                role = MediaRole.Participant;
            }
        }

        if (role is not { } granted)
        {
            return new MediaJoinResult(MediaJoinOutcome.NotAllowed);
        }

        var identity = $"u-{userId:N}";
        var participantPermissions = await ParticipantPermissionsAsync(meetingId, cancellationToken);
        if (granted == MediaRole.Host)
        {
            // A host is never kept out by the lobby, but a removal is still respected.
            var hostEntry = await entries.FindAsync(meetingId, identity, cancellationToken);
            return hostEntry?.Status == RoomEntryStatus.Removed
                ? new MediaJoinResult(MediaJoinOutcome.NotAllowed)
                : await Issue(meeting, identity, displayName, granted, canManageRoom: true,
                roomManagerIdentities: roomManagerIdentities, cancellationToken: cancellationToken);
        }

        if (granted == MediaRole.RoomManager)
        {
            var managerEntry = await entries.FindAsync(meetingId, identity, cancellationToken);
            return managerEntry?.Status == RoomEntryStatus.Removed
                ? new MediaJoinResult(MediaJoinOutcome.NotAllowed)
                : await Issue(meeting, identity, displayName, granted, canManageRoom: true,
                    roomManagerIdentities: roomManagerIdentities, cancellationToken: cancellationToken);
        }

        var gate = await GateAsync(meeting, identity, RoomEntryKind.Member, displayName, options.LobbyForMembers, cancellationToken);
        return gate == MediaJoinOutcome.Granted
            ? await Issue(meeting, identity, displayName, granted, canManageRoom: false, roomManagerIdentities,
                participantPermissions.Microphone, participantPermissions.ScreenShare,
                participantPermissions.FileShare.Contains(identity, StringComparer.Ordinal), cancellationToken)
            : new MediaJoinResult(gate);
    }

    /// <summary>
    /// A guest enters with the one-time invitation token. Any invalid, expired or revoked invitation gets the same refusal.
    /// </summary>
    public async Task<MediaJoinResult> JoinGuestAsync(Guid meetingId, Guid participantId, string? invitationToken, CancellationToken cancellationToken) =>
        Counted(await JoinGuestCoreAsync(meetingId, participantId, invitationToken, cancellationToken));

    private async Task<MediaJoinResult> JoinGuestCoreAsync(Guid meetingId, Guid participantId, string? invitationToken, CancellationToken cancellationToken)
    {
        if (await meetings.GetAsync(meetingId, cancellationToken) is not { } meeting)
        {
            return new MediaJoinResult(MediaJoinOutcome.NotAllowed);
        }

        // Check the room is open before consuming the invitation, so an early visit does not burn it.
        var precheck = Check(meeting);
        if (precheck != MediaJoinOutcome.Granted)
        {
            return precheck == MediaJoinOutcome.NotOpen && await participants.GetAsync(meetingId, participantId, cancellationToken) is null
                ? new MediaJoinResult(MediaJoinOutcome.NotAllowed)
                : new MediaJoinResult(precheck);
        }

        if (await participants.GetAsync(meetingId, participantId, cancellationToken) is not { } participant
            || !participant.TryRedeem(invitationToken, clock.GetUtcNow()))
        {
            return new MediaJoinResult(MediaJoinOutcome.NotAllowed);
        }

        await participants.SaveChangesAsync(cancellationToken);

        var guestIdentity = $"g-{participant.Id:N}";
        var guestGate = await GateAsync(meeting, guestIdentity, RoomEntryKind.Guest, participant.GuestName, options.LobbyForGuests, cancellationToken);
        var roomManagerIdentities = await RoomManagerIdentitiesAsync(meeting, cancellationToken);
        return guestGate == MediaJoinOutcome.Granted
            ? await Issue(meeting, guestIdentity, participant.GuestName, MediaRole.Guest, canManageRoom: false, roomManagerIdentities,
                participant.MicrophonePermissionGranted ? [guestIdentity] : [], participant.ScreenSharePermissionGranted ? [guestIdentity] : [],
                participant.FileSharePermissionGranted, cancellationToken)
            : new MediaJoinResult(guestGate);
    }

    /// <summary>
    /// Door check: removed or denied people are refused; with the lobby on, a newcomer is recorded as waiting until the host admits them;
    /// with it off, a newcomer is let in (and recorded) without waiting.
    /// </summary>
    private async Task<MediaJoinOutcome> GateAsync(
        Meeting meeting, string identity, RoomEntryKind kind, string? displayName, bool lobby, CancellationToken cancellationToken)
    {
        var entry = await entries.FindAsync(meeting.Id, identity, cancellationToken);
        if (entry is null)
        {
            if (!lobby)
            {
                return MediaJoinOutcome.Granted;
            }

            await entries.AddAsync(
                new RoomEntry(Guid.NewGuid(), tenant.RequiredTenantId, meeting.Id, identity, kind, displayName ?? string.Empty, clock.GetUtcNow()),
                cancellationToken);
            await entries.SaveChangesAsync(cancellationToken);
            return MediaJoinOutcome.Waiting;
        }

        return entry.Status switch
        {
            RoomEntryStatus.Admitted => MediaJoinOutcome.Granted,
            RoomEntryStatus.Waiting => lobby ? MediaJoinOutcome.Waiting : MediaJoinOutcome.Granted,
            _ => MediaJoinOutcome.NotAllowed,
        };
    }

    private async Task<MediaJoinResult> Issue(Meeting meeting, string identity, string? displayName, MediaRole role, bool canManageRoom,
        IReadOnlyList<string>? roomManagerIdentities = null, IReadOnlyList<string>? microphonePermissions = null,
        IReadOnlyList<string>? screenSharePermissions = null, bool fileSharePermissionGranted = false,
        CancellationToken cancellationToken = default)
    {
        var check = Check(meeting);
        if (check != MediaJoinOutcome.Granted)
        {
            return new MediaJoinResult(check);
        }

        var token = tokens.Issue(new MediaTokenRequest(
            RoomName(tenant.RequiredTenantId, meeting.Id),
            identity,
            displayName ?? string.Empty,
            role,
            TimeSpan.FromMinutes(Math.Clamp(options.TokenLifetimeMinutes, 1, MediaOptions.MaxLifetimeMinutes)),
            roomManagerIdentities, microphonePermissions, screenSharePermissions));
        return new MediaJoinResult(MediaJoinOutcome.Granted, token with
        {
            PresenterIdentity = $"u-{meeting.OrganizerId:N}",
            CanManageRoom = canManageRoom,
            RoomManagerIdentities = roomManagerIdentities ?? [$"u-{meeting.OrganizerId:N}"],
            WhiteboardEditorIdentities = await WhiteboardEditorIdentitiesAsync(meeting.Id, cancellationToken),
            FileShareIdentities = await FileShareIdentitiesAsync(meeting.Id, cancellationToken),
            MicrophonePermissionGranted = microphonePermissions?.Contains(identity, StringComparer.Ordinal) == true,
            ScreenSharePermissionGranted = screenSharePermissions?.Contains(identity, StringComparer.Ordinal) == true,
            FileSharePermissionGranted = fileSharePermissionGranted,
        });
    }

    private async Task<IReadOnlyList<string>> WhiteboardEditorIdentitiesAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        var identities = new List<string>();
        foreach (var participant in await participants.ListAsync(meetingId, cancellationToken))
        {
            if (participant.WhiteboardPermissionGranted && participant.Status is InvitationStatus.Invited or InvitationStatus.Accepted)
            {
                var identity = participant.UserId is { } userId ? $"u-{userId:N}" : $"g-{participant.Id:N}";
                if (await entries.FindAsync(meetingId, identity, cancellationToken) is not { Status: RoomEntryStatus.Removed or RoomEntryStatus.Denied })
                    identities.Add(identity);
            }
        }
        return identities;
    }

    private async Task<IReadOnlyList<string>> FileShareIdentitiesAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        var identities = new List<string>();
        foreach (var participant in await participants.ListAsync(meetingId, cancellationToken))
        {
            if (participant.FileSharePermissionGranted && participant.Status is InvitationStatus.Invited or InvitationStatus.Accepted)
            {
                var identity = participant.UserId is { } userId ? $"u-{userId:N}" : $"g-{participant.Id:N}";
                if (await entries.FindAsync(meetingId, identity, cancellationToken) is not { Status: RoomEntryStatus.Removed or RoomEntryStatus.Denied })
                    identities.Add(identity);
            }
        }
        return identities;
    }

    private async Task<(IReadOnlyList<string> Microphone, IReadOnlyList<string> ScreenShare, IReadOnlyList<string> FileShare)> ParticipantPermissionsAsync(Guid meetingId, CancellationToken cancellationToken)
    {
        var microphone = new List<string>();
        var screenShare = new List<string>();
        var fileShare = new List<string>();
        foreach (var participant in await participants.ListAsync(meetingId, cancellationToken))
        {
            if (participant.Status is not (InvitationStatus.Invited or InvitationStatus.Accepted) || participant.UserId is not { } userId) continue;
            var identity = $"u-{userId:N}";
            if (participant.MicrophonePermissionGranted) microphone.Add(identity);
            if (participant.ScreenSharePermissionGranted) screenShare.Add(identity);
            if (participant.FileSharePermissionGranted) fileShare.Add(identity);
        }
        return (microphone, screenShare, fileShare);
    }

    private async Task<IReadOnlyList<string>> RoomManagerIdentitiesAsync(Meeting meeting, CancellationToken cancellationToken)
    {
        var identities = new HashSet<string>(StringComparer.Ordinal) { $"u-{meeting.OrganizerId:N}" };
        if (meeting.CommitteeId is { } committeeId
            && await committees.GetAsync(committeeId, cancellationToken) is { IsActive: true } committee)
        {
            foreach (var member in committee.Members.Where(member => member.Role is CommitteeRole.Chair or CommitteeRole.Secretary))
            {
                if (await memberships.FindAsync(tenant.RequiredTenantId, member.UserId, cancellationToken) is { IsActive: true })
                    identities.Add($"u-{member.UserId:N}");
            }
        }

        if (meeting.CommitteeId is null)
        {
            foreach (var secretary in await memberships.ListForTenantAsync(tenant.RequiredTenantId, cancellationToken))
            {
                if (secretary.IsActive && secretary.HasRole(Roles.Secretary)) identities.Add($"u-{secretary.UserId:N}");
            }
        }
        return identities.Order(StringComparer.Ordinal).ToArray();
    }

    private async Task<bool> IsRoomSecretaryOrCommitteeOfficerAsync(Meeting meeting, Guid userId, CancellationToken cancellationToken)
    {
        if (await memberships.FindAsync(tenant.RequiredTenantId, userId, cancellationToken) is not { IsActive: true } membership) return false;
        if (meeting.CommitteeId is not { } committeeId) return membership.HasRole(Roles.Secretary);
        var committee = await committees.GetAsync(committeeId, cancellationToken);
        return committee is { IsActive: true }
            && committee.Members.Any(member => member.UserId == userId
                && member.Role is CommitteeRole.Secretary or CommitteeRole.Chair);
    }

    private MediaJoinOutcome Check(Meeting meeting)
    {
        if (!tokens.IsConfigured)
        {
            return MediaJoinOutcome.NotConfigured;
        }

        if (meeting.Mode == MeetingMode.InPerson)
        {
            return MediaJoinOutcome.NotOnline;
        }

        if (meeting.Status is not (MeetingStatus.Scheduled or MeetingStatus.InProgress)
            || meeting.StartUtc is not { } start || meeting.EndUtc is not { } end)
        {
            return MediaJoinOutcome.NotOpen;
        }

        var now = clock.GetUtcNow();
        var opens = start - TimeSpan.FromMinutes(options.JoinOpensMinutesBeforeStart);
        var closes = end + TimeSpan.FromMinutes(options.JoinClosesMinutesAfterEnd);
        return now >= opens && now <= closes ? MediaJoinOutcome.Granted : MediaJoinOutcome.NotOpen;
    }
}
