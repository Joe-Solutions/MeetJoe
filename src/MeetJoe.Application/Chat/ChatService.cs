using MeetJoe.Application.Common;
using MeetJoe.Contracts;
using Microsoft.EntityFrameworkCore;
using Domain = MeetJoe.Domain;

namespace MeetJoe.Application.Chat;

/// <summary>1:1 and group conversations, plus messages in both conversations and channels.</summary>
public sealed class ChatService(IAppDbContext db, IRealtimePublisher realtime, TimeProvider time)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    public async Task<IReadOnlyList<ConversationDto>> GetConversationsAsync(
        Guid userId, Guid organizationId, CancellationToken ct = default)
    {
        await db.RequireMembershipAsync(userId, organizationId, ct);
        var conversations = await LoadConversationsAsync(
            userId, db.ConversationMembers.Where(m => m.UserId == userId && m.Conversation.OrganizationId == organizationId), ct);
        return conversations;
    }

    public async Task<ConversationDto> CreateConversationAsync(
        Guid userId, Guid organizationId, CreateConversationRequest request, CancellationToken ct = default)
    {
        await db.RequireMembershipAsync(userId, organizationId, ct);

        var others = (request.MemberIds ?? []).Where(id => id != userId).Distinct().ToList();
        if (others.Count == 0) throw AppException.Validation("Choose at least one other person.");

        var knownMembers = await db.Memberships.CountAsync(
            m => m.OrganizationId == organizationId && others.Contains(m.UserId), ct);
        if (knownMembers != others.Count)
            throw AppException.Validation("Everyone in a conversation must belong to the organization.");

        var now = time.Now();
        Domain.Conversation conversation;
        if (others.Count == 1)
        {
            var existing = await FindDirectAsync(organizationId, userId, others[0], ct);
            if (existing is not null) return await GetConversationAsync(userId, existing.Value, ct);
            conversation = Domain.Conversation.CreateDirect(organizationId, userId, others[0], now);
        }
        else
        {
            conversation = Domain.Conversation.CreateGroup(organizationId, userId, others, request.Title, now);
        }

        db.Conversations.Add(conversation);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (conversation.Kind == Domain.ConversationKind.Direct)
        {
            // Both people started the same direct chat at once; the unique key let one through.
            db.Conversations.Remove(conversation);
            var winner = await FindDirectAsync(organizationId, userId, others[0], ct);
            if (winner is null) throw;
            return await GetConversationAsync(userId, winner.Value, ct);
        }

        await realtime.ConversationsChangedAsync(conversation.Members.Select(m => m.UserId).ToList(), ct);
        return await GetConversationAsync(userId, conversation.Id, ct);
    }

    public async Task<ConversationDto> UpdateConversationPrefsAsync(
        Guid userId, Guid conversationId, UpdateConversationPrefsRequest request, CancellationToken ct = default)
    {
        var member = await db.ConversationMembers.FirstOrDefaultAsync(
                         m => m.ConversationId == conversationId && m.UserId == userId, ct)
                     ?? throw AppException.NotFound("Conversation");
        member.SetPreferences(request.IsMuted, request.IsPinned, request.NotifyMode.ToDomain(), time.Now());
        await db.SaveChangesAsync(ct);
        return await GetConversationAsync(userId, conversationId, ct);
    }

    public async Task<ConversationDto> AddMemberAsync(
        Guid userId, Guid conversationId, AddConversationMemberRequest request, CancellationToken ct = default)
    {
        var conversation = await RequireGroupMembershipAsync(userId, conversationId, ct);

        var inOrg = await db.Memberships.AnyAsync(
            m => m.OrganizationId == conversation.OrganizationId && m.UserId == request.UserId, ct);
        if (!inOrg) throw AppException.Validation("That person must belong to the organization.");

        var notify = conversation.Members.Select(m => m.UserId).Append(request.UserId).Distinct().ToList();
        try
        {
            conversation.AddMember(request.UserId, time.Now());
        }
        catch (Domain.DomainException ex)
        {
            throw AppException.Validation(ex.Message);
        }

        await db.SaveChangesAsync(ct);
        await realtime.ConversationsChangedAsync(notify, ct);
        return await GetConversationAsync(userId, conversationId, ct);
    }

    /// <summary>
    /// Removes a member (or leaves when <paramref name="memberUserId"/> is the caller).
    /// When the last person leaves, the group is deleted and this returns null.
    /// </summary>
    public async Task<ConversationDto?> RemoveMemberAsync(
        Guid userId, Guid conversationId, Guid memberUserId, CancellationToken ct = default)
    {
        var conversation = await RequireGroupMembershipAsync(userId, conversationId, ct);
        // Anyone in the group can remove others; leaving yourself is always allowed.
        if (memberUserId != userId && conversation.Members.All(m => m.UserId != memberUserId))
            throw AppException.Validation("That person is not in this conversation.");

        var notify = conversation.Members.Select(m => m.UserId).ToList();
        try
        {
            conversation.RemoveMember(memberUserId);
        }
        catch (Domain.DomainException ex)
        {
            throw AppException.Validation(ex.Message);
        }

        if (conversation.IsEmpty)
        {
            await PurgeEmptyGroupAsync(conversation, ct);
            await realtime.ConversationsChangedAsync(notify, ct);
            return null;
        }

        await db.SaveChangesAsync(ct);
        await realtime.ConversationsChangedAsync(notify, ct);

        // If the caller left, they can no longer load the conversation.
        if (memberUserId == userId)
            return null;

        return await GetConversationAsync(userId, conversationId, ct);
    }

    public async Task<ConversationDto> RenameAsync(
        Guid userId, Guid conversationId, RenameConversationRequest request, CancellationToken ct = default)
    {
        var conversation = await RequireGroupMembershipAsync(userId, conversationId, ct);
        try
        {
            conversation.Rename(userId, request.Title);
        }
        catch (Domain.DomainException ex)
        {
            throw AppException.Validation(ex.Message);
        }

        await db.SaveChangesAsync(ct);
        await realtime.ConversationsChangedAsync(conversation.Members.Select(m => m.UserId).ToList(), ct);
        return await GetConversationAsync(userId, conversationId, ct);
    }

    private async Task PurgeEmptyGroupAsync(Domain.Conversation conversation, CancellationToken ct)
    {
        var conversationId = conversation.Id;

        var activities = await db.ActivityItems.Where(a => a.ConversationId == conversationId).ToListAsync(ct);
        db.ActivityItems.RemoveRange(activities);

        var calls = await db.Calls.Where(c => c.ConversationId == conversationId).ToListAsync(ct);
        db.Calls.RemoveRange(calls);

        // Replies first — parent FK is Restrict.
        var replies = await db.Messages
            .Where(m => m.ConversationId == conversationId && m.ParentMessageId != null)
            .ToListAsync(ct);
        db.Messages.RemoveRange(replies);
        var roots = await db.Messages.Where(m => m.ConversationId == conversationId).ToListAsync(ct);
        db.Messages.RemoveRange(roots);

        var files = await db.Files.Where(f => f.ConversationId == conversationId).ToListAsync(ct);
        foreach (var file in files)
            file.DetachFromConversation();

        db.Conversations.Remove(conversation);
        await db.SaveChangesAsync(ct);
    }

    private async Task<Domain.Conversation> RequireGroupMembershipAsync(
        Guid userId, Guid conversationId, CancellationToken ct)
    {
        var conversation = await db.Conversations
                               .Include(c => c.Members)
                               .FirstOrDefaultAsync(c => c.Id == conversationId, ct)
                           ?? throw AppException.NotFound("Conversation");
        if (conversation.Members.All(m => m.UserId != userId))
            throw AppException.NotFound("Conversation");
        if (conversation.Kind != Domain.ConversationKind.Group)
            throw AppException.Validation("Only group conversations can change membership.");
        return conversation;
    }

    public async Task<IReadOnlyList<MessageDto>> GetMessagesAsync(
        Guid userId, Guid? conversationId, Guid? channelId, DateTimeOffset? before, int? limit, CancellationToken ct = default)
    {
        await db.ResolveTargetAsync(userId, conversationId, channelId, ct);

        // Full stream (roots + replies) so Messenger-style quoted replies appear inline.
        var query = conversationId is { } cid
            ? db.Messages.AsNoTracking().Where(m => m.ConversationId == cid)
            : db.Messages.AsNoTracking().Where(m => m.ChannelId == channelId);
        if (before is { } cutoff)
        {
            var utc = cutoff.ToUniversalTime();
            query = query.Where(m => m.CreatedAt < utc);
        }

        var page = await ProjectMessagesAsync(
            query.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
                .Take(Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize)),
            userId, ct);

        page.Reverse(); // Oldest first, the order a thread is read in.
        return page;
    }

    public async Task<IReadOnlyList<MessageDto>> GetMeetingMessagesAsync(
        Guid userId, Guid meetingId, DateTimeOffset? before, int? limit, CancellationToken ct = default)
    {
        await db.ResolveTargetAsync(userId, null, null, ct, meetingId);

        var query = db.Messages.AsNoTracking().Where(m => m.MeetingId == meetingId && m.ParentMessageId == null);
        if (before is { } cutoff)
        {
            var utc = cutoff.ToUniversalTime();
            query = query.Where(m => m.CreatedAt < utc);
        }

        var page = await ProjectMessagesAsync(
            query.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id)
                .Take(Math.Clamp(limit ?? DefaultPageSize, 1, MaxPageSize)),
            userId, ct);
        page.Reverse();
        return page;
    }

    public async Task<IReadOnlyList<MessageDto>> GetRepliesAsync(
        Guid userId, Guid parentMessageId, CancellationToken ct = default)
    {
        var parent = await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == parentMessageId, ct)
                     ?? throw AppException.NotFound("Message");
        await db.ResolveTargetAsync(userId, parent.ConversationId, parent.ChannelId, ct, parent.MeetingId);

        var page = await ProjectMessagesAsync(
            db.Messages.AsNoTracking()
                .Where(m => m.ParentMessageId == parentMessageId)
                .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id),
            userId, ct);
        return page;
    }

    public async Task<MessageDto> SendAsync(Guid userId, SendMessageRequest request, CancellationToken ct = default)
    {
        var target = await db.ResolveTargetAsync(
            userId, request.ConversationId, request.ChannelId, ct, request.MeetingId);
        var now = time.Now();

        Domain.Message? parent = null;
        if (request.ParentMessageId is { } parentId)
        {
            parent = await db.Messages.FirstOrDefaultAsync(m => m.Id == parentId, ct)
                     ?? throw AppException.NotFound("Message");
            if (parent.IsDeleted) throw AppException.Validation("That message was deleted.");
            if (parent.ConversationId != request.ConversationId
                || parent.ChannelId != request.ChannelId
                || parent.MeetingId != request.MeetingId)
                throw AppException.Validation("A reply must stay in the same conversation, channel, or meeting.");
        }

        var fileIds = (request.AttachmentIds ?? []).Distinct().ToList();
        var files = new List<Domain.FileObject>();
        if (fileIds.Count > 0)
        {
            // Only the uploader's own, not-yet-sent files that were uploaded to this same place.
            files = await db.Files
                .Where(f => fileIds.Contains(f.Id)
                            && f.UploaderId == userId
                            && f.ConversationId == request.ConversationId
                            && f.ChannelId == request.ChannelId
                            && f.MeetingId == request.MeetingId
                            && !db.Attachments.Any(a => a.FileObjectId == f.Id))
                .ToListAsync(ct);
            if (files.Count != fileIds.Count)
                throw AppException.Validation("One or more attachments are no longer available.");
        }

        var message = Domain.Message.Create(
            target.OrganizationId, userId, request.ConversationId, request.ChannelId, request.Body, fileIds, now,
            request.ParentMessageId, request.MeetingId);
        db.Messages.Add(message);

        if (parent is not null) parent.AddReply();

        if (target.Conversation is { } conversation)
        {
            conversation.RecordMessage(message);
            if (parent is null)
                conversation.Members.First(m => m.UserId == userId).MarkRead(now);
        }

        var activityRecipients = await BuildActivityAsync(userId, message, parent, target, now, ct);
        await db.SaveChangesAsync(ct);

        var dto = await GetMessageDtoAsync(message.Id, userId, ct);
        if (request.MeetingId is not null)
            await realtime.MeetingChatAsync(target.MemberIds, dto, ct);
        else
            await realtime.MessageCreatedAsync(target.MemberIds, dto, ct);
        if (activityRecipients.Count > 0)
            await realtime.ActivityChangedAsync(activityRecipients, ct);
        if (target.Conversation is not null)
            await realtime.ConversationsChangedAsync(target.MemberIds, ct);
        return dto;
    }

    public async Task<MessageDto> EditAsync(
        Guid userId, Guid messageId, EditMessageRequest request, CancellationToken ct = default)
    {
        var message = await db.Messages.Include(m => m.Attachments)
                          .FirstOrDefaultAsync(m => m.Id == messageId, ct)
                      ?? throw AppException.NotFound("Message");
        if (message.SenderId != userId) throw AppException.Forbidden("Only the author can edit this message.");

        var target = await db.ResolveTargetAsync(userId, message.ConversationId, message.ChannelId, ct, message.MeetingId);
        var now = time.Now();
        message.Edit(request.Body, now);

        if (target.Conversation is { } conversation
            && conversation.LastMessageAt == message.CreatedAt)
        {
            conversation.RecordMessage(message);
        }

        await db.SaveChangesAsync(ct);

        var dto = await GetMessageDtoAsync(message.Id, userId, ct);
        await realtime.MessageUpdatedAsync(target.MemberIds, dto, ct);
        return dto;
    }

    public async Task<MessageDto> DeleteAsync(Guid userId, Guid messageId, CancellationToken ct = default)
    {
        var message = await db.Messages.Include(m => m.Attachments)
                          .FirstOrDefaultAsync(m => m.Id == messageId, ct)
                      ?? throw AppException.NotFound("Message");
        if (message.SenderId != userId) throw AppException.Forbidden("Only the author can delete this message.");

        var target = await db.ResolveTargetAsync(userId, message.ConversationId, message.ChannelId, ct, message.MeetingId);
        var now = time.Now();
        message.SoftDelete(now);

        if (message.ParentMessageId is { } parentId)
        {
            var parent = await db.Messages.FirstOrDefaultAsync(m => m.Id == parentId, ct);
            parent?.RemoveReply();
        }

        if (target.Conversation is { } conversation
            && conversation.LastMessageAt == message.CreatedAt)
        {
            conversation.RecordMessage(message);
        }

        await db.SaveChangesAsync(ct);

        var dto = await GetMessageDtoAsync(message.Id, userId, ct);
        await realtime.MessageUpdatedAsync(target.MemberIds, dto, ct);
        return dto;
    }

    public async Task<MessageDto> ToggleReactionAsync(
        Guid userId, Guid messageId, ToggleReactionRequest request, CancellationToken ct = default)
    {
        var message = await db.Messages.Include(m => m.Reactions)
                          .FirstOrDefaultAsync(m => m.Id == messageId, ct)
                      ?? throw AppException.NotFound("Message");
        if (message.IsDeleted) throw AppException.Validation("That message was deleted.");

        var target = await db.ResolveTargetAsync(userId, message.ConversationId, message.ChannelId, ct, message.MeetingId);
        var now = time.Now();
        var emoji = request.Emoji?.Trim() ?? string.Empty;
        var existing = message.Reactions.FirstOrDefault(r => r.UserId == userId && r.Emoji == emoji);

        List<Guid> activityRecipients = [];
        if (existing is not null)
        {
            db.MessageReactions.Remove(existing);
        }
        else
        {
            var reaction = Domain.MessageReaction.Create(message.Id, userId, emoji, now);
            db.MessageReactions.Add(reaction);

            if (message.SenderId != userId)
            {
                var actorName = await db.Users.Where(u => u.Id == userId).Select(u => u.DisplayName).FirstAsync(ct);
                var activity = Domain.ActivityItem.Create(
                    target.OrganizationId, message.SenderId, userId, Domain.ActivityKind.Reaction,
                    message.Id, message.ConversationId, message.ChannelId,
                    $"{actorName} reacted with {reaction.Emoji}", now, message.MeetingId);
                db.ActivityItems.Add(activity);
                activityRecipients.Add(message.SenderId);
            }
        }

        await db.SaveChangesAsync(ct);

        var dto = await GetMessageDtoAsync(message.Id, userId, ct);
        await realtime.MessageUpdatedAsync(target.MemberIds, dto, ct);
        if (activityRecipients.Count > 0)
            await realtime.ActivityChangedAsync(activityRecipients, ct);
        return dto;
    }

    /// <summary>
    /// Pins or unpins a message for everyone in its chat. At most
    /// <see cref="Domain.Message.MaxPinnedPerTarget"/> stay pinned; pinning another drops the oldest pin.
    /// </summary>
    public async Task<MessageDto> TogglePinAsync(Guid userId, Guid messageId, CancellationToken ct = default)
    {
        var message = await db.Messages.FirstOrDefaultAsync(m => m.Id == messageId, ct)
                      ?? throw AppException.NotFound("Message");
        if (message.IsDeleted) throw AppException.Validation("That message was deleted.");
        if (message.ParentMessageId is not null)
            throw AppException.Validation("Pin a message in the main chat, not a reply.");

        var target = await db.ResolveTargetAsync(userId, message.ConversationId, message.ChannelId, ct, message.MeetingId);
        var now = time.Now();

        if (message.IsPinned)
        {
            message.Unpin();
        }
        else
        {
            var pinnedQuery = db.Messages.Where(m => m.PinnedAt != null && m.Id != message.Id);
            if (message.ConversationId is { } conversationId)
                pinnedQuery = pinnedQuery.Where(m => m.ConversationId == conversationId);
            else if (message.ChannelId is { } channelId)
                pinnedQuery = pinnedQuery.Where(m => m.ChannelId == channelId);
            else
                pinnedQuery = pinnedQuery.Where(m => m.MeetingId == message.MeetingId);

            var existingPins = await pinnedQuery.OrderBy(m => m.PinnedAt).ThenBy(m => m.Id).ToListAsync(ct);
            while (existingPins.Count >= Domain.Message.MaxPinnedPerTarget)
            {
                existingPins[0].Unpin();
                existingPins.RemoveAt(0);
            }

            message.Pin(userId, now);
        }

        await db.SaveChangesAsync(ct);

        var dto = await GetMessageDtoAsync(message.Id, userId, ct);
        await realtime.MessageUpdatedAsync(target.MemberIds, dto, ct);
        return dto;
    }

    public async Task<IReadOnlyList<MessageDto>> GetPinnedMessagesAsync(
        Guid userId, Guid? conversationId, Guid? channelId, Guid? meetingId = null, CancellationToken ct = default)
    {
        await db.ResolveTargetAsync(userId, conversationId, channelId, ct, meetingId);
        IQueryable<Domain.Message> query = db.Messages.AsNoTracking()
            .Where(m => m.PinnedAt != null && m.DeletedAt == null && m.ParentMessageId == null);
        if (conversationId is { } cid)
            query = query.Where(m => m.ConversationId == cid);
        else if (channelId is { } chid)
            query = query.Where(m => m.ChannelId == chid);
        else
            query = query.Where(m => m.MeetingId == meetingId);

        return await ProjectMessagesAsync(
            query.OrderByDescending(m => m.PinnedAt).ThenByDescending(m => m.Id),
            userId, ct);
    }

    public async Task MarkReadAsync(Guid userId, Guid conversationId, CancellationToken ct = default)
    {
        var member = await db.ConversationMembers
                         .Include(m => m.Conversation).ThenInclude(c => c.Members)
                         .FirstOrDefaultAsync(m => m.ConversationId == conversationId && m.UserId == userId, ct)
                     ?? throw AppException.NotFound("Conversation");
        var now = time.Now();
        member.MarkRead(now);

        // Opening the chat clears @ mention badges for this conversation.
        var mentions = await db.ActivityItems
            .Where(a => a.RecipientId == userId
                        && a.ConversationId == conversationId
                        && a.Kind == Domain.ActivityKind.Mention
                        && a.ReadAt == null)
            .ToListAsync(ct);
        foreach (var item in mentions) item.MarkRead(now);

        await db.SaveChangesAsync(ct);

        var receipt = new ReadReceiptDto(conversationId, null, userId, now);
        await realtime.ReadReceiptAsync(member.Conversation.Members.Select(m => m.UserId).ToList(), receipt, ct);
        if (mentions.Count > 0)
            await realtime.ActivityChangedAsync([userId], ct);
    }

    public async Task MarkChannelReadAsync(Guid userId, Guid channelId, CancellationToken ct = default)
    {
        var target = await db.ResolveTargetAsync(userId, null, channelId, ct);
        var now = time.Now();
        var member = await db.ChannelMembers.FirstOrDefaultAsync(
            m => m.ChannelId == channelId && m.UserId == userId, ct);
        if (member is null)
        {
            // Standard channels have no membership row until prefs/read — create one to track LastReadAt.
            member = new Domain.ChannelMember(channelId, userId, Domain.ChannelRole.Member, now);
            db.ChannelMembers.Add(member);
        }

        member.MarkRead(now);
        await db.SaveChangesAsync(ct);

        var receipt = new ReadReceiptDto(null, channelId, userId, now);
        await realtime.ReadReceiptAsync(target.MemberIds, receipt, ct);
    }

    /// <summary>Read cursors for everyone who can see the channel (workspace or private members).</summary>
    public async Task<IReadOnlyList<ReadCursorDto>> GetChannelReadCursorsAsync(
        Guid userId, Guid channelId, CancellationToken ct = default)
    {
        var target = await db.ResolveTargetAsync(userId, null, channelId, ct);
        var memberIds = target.MemberIds;
        var cursors = await db.ChannelMembers
            .Where(m => m.ChannelId == channelId && memberIds.Contains(m.UserId))
            .Select(m => new { m.UserId, m.User.DisplayName, m.LastReadAt })
            .ToListAsync(ct);
        var byId = cursors.ToDictionary(c => c.UserId);

        var names = await db.Users
            .Where(u => memberIds.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName })
            .ToListAsync(ct);

        return names
            .OrderBy(n => n.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(n => byId.TryGetValue(n.Id, out var c)
                ? new ReadCursorDto(n.Id, n.DisplayName, c.LastReadAt)
                : new ReadCursorDto(n.Id, n.DisplayName, DateTimeOffset.MinValue))
            .ToList();
    }

    public async Task SetTypingAsync(
        Guid userId, Guid? conversationId, Guid? channelId, bool isTyping, CancellationToken ct = default)
    {
        var target = await db.ResolveTargetAsync(userId, conversationId, channelId, ct);
        var displayName = await db.Users.Where(u => u.Id == userId).Select(u => u.DisplayName).FirstAsync(ct);
        var dto = new TypingDto(conversationId, channelId, userId, displayName, isTyping);
        var others = target.MemberIds.Where(id => id != userId).ToList();
        if (others.Count > 0) await realtime.TypingAsync(others, dto, ct);
    }

    private async Task<List<Guid>> BuildActivityAsync(
        Guid userId,
        Domain.Message message,
        Domain.Message? parent,
        MessageTarget target,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var recipients = new HashSet<Guid>();
        var actorName = await db.Users.Where(u => u.Id == userId).Select(u => u.DisplayName).FirstAsync(ct);

        if (parent is not null && parent.SenderId != userId)
        {
            db.ActivityItems.Add(Domain.ActivityItem.Create(
                target.OrganizationId, parent.SenderId, userId, Domain.ActivityKind.Reply,
                message.Id, message.ConversationId, message.ChannelId,
                $"{actorName} replied: {message.Preview()}", now, message.MeetingId));
            recipients.Add(parent.SenderId);
        }

        if (message.Body.Length > 0 && message.ConversationId is not null)
        {
            var people = await db.Users
                .Where(u => target.MemberIds.Contains(u.Id) && u.Id != userId)
                .Select(u => new { u.Id, u.DisplayName })
                .ToListAsync(ct);
            var (mentionEveryone, mentionedIds) = ResolveMentions(message.Body, people.Select(p => (p.Id, p.DisplayName)));
            if (mentionEveryone || mentionedIds.Count > 0)
            {
                var place = await ConversationLabelAsync(message.ConversationId.Value, ct);
                IEnumerable<Guid> targets = mentionEveryone
                    ? people.Select(p => p.Id)
                    : mentionedIds;
                foreach (var recipientId in targets)
                {
                    if (!recipients.Add(recipientId)) continue;
                    var summary = mentionEveryone
                        ? $"{actorName} mentioned everyone in {place}: {message.Preview()}"
                        : $"{actorName} mentioned you in {place}: {message.Preview()}";
                    db.ActivityItems.Add(Domain.ActivityItem.Create(
                        target.OrganizationId, recipientId, userId, Domain.ActivityKind.Mention,
                        message.Id, message.ConversationId, message.ChannelId,
                        summary, now, message.MeetingId));
                }
            }
        }

        return recipients.ToList();
    }

    /// <summary>
    /// Resolves @everyone and @Display Name mentions (longest name wins for multi-word names).
    /// </summary>
    internal static (bool Everyone, HashSet<Guid> UserIds) ResolveMentions(
        string body, IEnumerable<(Guid Id, string DisplayName)> members)
    {
        var everyone = false;
        var ids = new HashSet<Guid>();
        var names = members
            .Where(m => !string.IsNullOrWhiteSpace(m.DisplayName))
            .OrderByDescending(m => m.DisplayName.Length)
            .ToList();

        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] != '@') continue;
            if (i > 0 && !char.IsWhiteSpace(body[i - 1])) continue;
            var slice = body[(i + 1)..];
            if (slice.StartsWith("everyone", StringComparison.OrdinalIgnoreCase)
                && (slice.Length == 8 || !char.IsLetterOrDigit(slice[8])))
            {
                everyone = true;
                continue;
            }

            foreach (var (id, name) in names)
            {
                if (!slice.StartsWith(name, StringComparison.OrdinalIgnoreCase)) continue;
                var end = name.Length;
                if (end < slice.Length && char.IsLetterOrDigit(slice[end])) continue;
                ids.Add(id);
                break;
            }
        }

        return (everyone, ids);
    }

    private async Task<string> ConversationLabelAsync(Guid conversationId, CancellationToken ct)
    {
        var row = await db.Conversations.AsNoTracking()
            .Where(c => c.Id == conversationId)
            .Select(c => new
            {
                c.Title,
                Names = c.Members.Select(m => m.User.DisplayName).OrderBy(n => n).ToList(),
            })
            .FirstOrDefaultAsync(ct);
        if (row is null) return "a group";
        if (!string.IsNullOrWhiteSpace(row.Title)) return row.Title!;
        return row.Names.Count == 0 ? "a group" : string.Join(", ", row.Names.Take(3));
    }

    private async Task<MessageDto> GetMessageDtoAsync(Guid messageId, Guid viewerId, CancellationToken ct)
    {
        var list = await ProjectMessagesAsync(
            db.Messages.AsNoTracking().Where(m => m.Id == messageId), viewerId, ct);
        return list.FirstOrDefault() ?? throw AppException.NotFound("Message");
    }

    private static async Task<List<MessageDto>> ProjectMessagesAsync(
        IQueryable<Domain.Message> query, Guid viewerId, CancellationToken ct)
    {
        var rows = await query
            .Select(m => new
            {
                m.Id,
                m.ConversationId,
                m.ChannelId,
                m.SenderId,
                SenderName = m.Sender.DisplayName,
                SenderAvatarKey = m.Sender.AvatarStorageKey,
                SenderAvatarUpdatedAt = m.Sender.AvatarUpdatedAt,
                Body = m.DeletedAt == null ? m.Body : string.Empty,
                m.CreatedAt,
                Attachments = m.Attachments
                    .Select(a => new AttachmentDto(
                        a.FileObjectId, a.FileObject.FileName, a.FileObject.ContentType, a.FileObject.Size))
                    .ToList(),
                m.ParentMessageId,
                m.EditedAt,
                IsDeleted = m.DeletedAt != null,
                m.ReplyCount,
                ReactionRows = m.Reactions
                    .Select(r => new
                    {
                        r.Emoji,
                        r.UserId,
                        DisplayName = r.User.DisplayName,
                        AvatarKey = r.User.AvatarStorageKey,
                        AvatarUpdatedAt = r.User.AvatarUpdatedAt,
                        r.CreatedAt,
                    })
                    .ToList(),
                m.MeetingId,
                m.LinkPreviewUrl,
                m.LinkPreviewTitle,
                m.LinkPreviewDescription,
                ParentSenderId = m.Parent == null ? (Guid?)null : m.Parent.SenderId,
                ParentSenderName = m.Parent == null ? null : m.Parent.Sender.DisplayName,
                ParentSenderAvatarKey = m.Parent == null ? null : m.Parent.Sender.AvatarStorageKey,
                ParentSenderAvatarUpdatedAt = m.Parent == null ? (DateTimeOffset?)null : m.Parent.Sender.AvatarUpdatedAt,
                ParentBody = m.Parent == null
                    ? null
                    : m.Parent.DeletedAt == null ? m.Parent.Body : string.Empty,
                ParentCreatedAt = m.Parent == null ? (DateTimeOffset?)null : m.Parent.CreatedAt,
                ParentIsDeleted = m.Parent != null && m.Parent.DeletedAt != null,
                m.PinnedAt,
                PinnedById = m.PinnedByUserId,
                PinnedByName = m.PinnedBy == null ? null : m.PinnedBy.DisplayName,
                PinnedByAvatarKey = m.PinnedBy == null ? null : m.PinnedBy.AvatarStorageKey,
                PinnedByAvatarUpdatedAt = m.PinnedBy == null ? (DateTimeOffset?)null : m.PinnedBy.AvatarUpdatedAt,
            })
            .ToListAsync(ct);

        return rows.Select(m => new MessageDto(
                m.Id,
                m.ConversationId,
                m.ChannelId,
                new UserSummaryDto(
                    m.SenderId,
                    m.SenderName,
                    Mapping.AvatarUrl(m.SenderId, m.SenderAvatarKey, m.SenderAvatarUpdatedAt)),
                m.Body,
                m.CreatedAt,
                m.Attachments,
                m.ParentMessageId,
                m.EditedAt,
                m.IsDeleted,
                m.ReplyCount,
                m.ReactionRows
                    .GroupBy(r => r.Emoji)
                    .OrderBy(g => g.Key)
                    .Select(g => new ReactionSummaryDto(
                        g.Key,
                        g.Count(),
                        g.Any(r => r.UserId == viewerId),
                        g.OrderBy(r => r.CreatedAt).ThenBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
                            .Select(r => new UserSummaryDto(
                                r.UserId,
                                r.DisplayName,
                                Mapping.AvatarUrl(r.UserId, r.AvatarKey, r.AvatarUpdatedAt)))
                            .ToList()))
                    .ToList(),
                m.MeetingId,
                m.LinkPreviewUrl == null
                    ? null
                    : new LinkPreviewDto(m.LinkPreviewUrl, m.LinkPreviewTitle, m.LinkPreviewDescription),
                m.ParentSenderId is { } parentSenderId
                    ? new UserSummaryDto(
                        parentSenderId,
                        m.ParentSenderName ?? "Someone",
                        Mapping.AvatarUrl(parentSenderId, m.ParentSenderAvatarKey, m.ParentSenderAvatarUpdatedAt))
                    : null,
                m.ParentBody,
                m.ParentCreatedAt,
                m.ParentIsDeleted,
                m.PinnedAt,
                m.PinnedById is { } pinnedById
                    ? new UserSummaryDto(
                        pinnedById,
                        m.PinnedByName ?? "Someone",
                        Mapping.AvatarUrl(pinnedById, m.PinnedByAvatarKey, m.PinnedByAvatarUpdatedAt))
                    : null))
            .ToList();
    }

    private async Task<Guid?> FindDirectAsync(Guid organizationId, Guid userA, Guid userB, CancellationToken ct)
    {
        var key = Domain.Conversation.DirectKeyFor(userA, userB);
        var id = await db.Conversations
            .Where(c => c.OrganizationId == organizationId && c.DirectKey == key)
            .Select(c => (Guid?)c.Id)
            .FirstOrDefaultAsync(ct);
        return id;
    }

    private async Task<ConversationDto> GetConversationAsync(Guid userId, Guid conversationId, CancellationToken ct)
    {
        var conversations = await LoadConversationsAsync(
            userId, db.ConversationMembers.Where(m => m.UserId == userId && m.ConversationId == conversationId), ct);
        return conversations.FirstOrDefault() ?? throw AppException.NotFound("Conversation");
    }

    private async Task<List<ConversationDto>> LoadConversationsAsync(
        Guid userId, IQueryable<Domain.ConversationMember> mine, CancellationToken ct)
    {
        var rows = await mine
            .Select(m => new
            {
                m.Conversation.Id,
                m.Conversation.Kind,
                m.Conversation.Title,
                m.Conversation.CreatedById,
                m.Conversation.LastMessagePreview,
                m.Conversation.LastMessageAt,
                m.Conversation.CreatedAt,
                m.IsMuted,
                m.IsPinned,
                m.NotifyMode,
                m.PinnedAt,
                Unread = db.Messages.Count(x =>
                    x.ConversationId == m.ConversationId
                    && x.ParentMessageId == null
                    && x.DeletedAt == null
                    && x.SenderId != userId
                    && x.CreatedAt > m.LastReadAt),
                HasUnreadMention = db.ActivityItems.Any(a =>
                    a.ConversationId == m.ConversationId
                    && a.RecipientId == userId
                    && a.Kind == Domain.ActivityKind.Mention
                    && a.ReadAt == null),
            })
            .ToListAsync(ct);

        var ids = rows.Select(r => r.Id).ToList();
        var members = await db.ConversationMembers
            .Where(m => ids.Contains(m.ConversationId))
            .Select(m => new
            {
                m.ConversationId,
                m.UserId,
                m.User.DisplayName,
                m.User.AvatarStorageKey,
                m.User.AvatarUpdatedAt,
                m.LastReadAt,
            })
            .ToListAsync(ct);
        var membersByConversation = members.ToLookup(m => m.ConversationId);

        return rows
            .OrderByDescending(r => r.IsPinned)
            .ThenByDescending(r => r.PinnedAt)
            .ThenByDescending(r => r.LastMessageAt ?? r.CreatedAt)
            .Select(r =>
            {
                var roster = membersByConversation[r.Id]
                    .OrderBy(m => m.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                return new ConversationDto(
                    r.Id,
                    r.Kind.ToContract(),
                    r.Title,
                    roster
                        .Select(m => new UserSummaryDto(
                            m.UserId, m.DisplayName, Mapping.AvatarUrl(m.UserId, m.AvatarStorageKey, m.AvatarUpdatedAt)))
                        .ToList(),
                    r.LastMessagePreview,
                    r.LastMessageAt,
                    r.Unread,
                    r.IsMuted,
                    r.IsPinned,
                    r.NotifyMode.ToContract(),
                    r.HasUnreadMention,
                    roster.Select(m => new ReadCursorDto(m.UserId, m.DisplayName, m.LastReadAt)).ToList(),
                    r.CreatedById);
            })
            .ToList();
    }
}
