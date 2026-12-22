using System.Diagnostics;
using System.Text.Json;
using NgBubbles.Core;
using Xunit;

namespace NgBubbles.Tests;

public sealed class Fixture : IAsyncDisposable
{
    private readonly Process process;
    private readonly string directory = Path.Combine(Path.GetTempPath(), "ngb-test-" + System.Guid.NewGuid());
    public string DirectoryPath => directory;
    public string Url { get; }
    public string Guid { get; }
    public MessagingClient Client { get; }
    public Diagnostics Log { get; } = new();
    private Fixture(Process process, JsonElement metadata)
    {
        this.process = process; Url = metadata.GetProperty("url").GetString()!; Guid = metadata.GetProperty("guid").GetString()!;
        Client = new(new Store(directory), Log, _ => Task.FromResult("synthetic-photo.png"));
    }
    public static async Task<Fixture> StartAsync()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "test", "native-fixture.cjs"))) root = root.Parent;
        if (root == null) throw new IOException("Cannot find test fixture.");
        var start = new ProcessStartInfo("node") { WorkingDirectory = root.FullName, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardInputEncoding = new System.Text.UTF8Encoding(false), StandardErrorEncoding = System.Text.Encoding.UTF8, UseShellExecute = false };
        start.ArgumentList.Add(Path.Combine(root.FullName, "test", "native-fixture.cjs"));
        var process = Process.Start(start)!;
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        if (line == null) throw new IOException(await process.StandardError.ReadToEndAsync());
        return new(process, JsonSerializer.Deserialize<JsonElement>(line));
    }
    public async Task<JsonElement> CommandAsync(object command)
    {
        await process.StandardInput.WriteLineAsync(Json.Write(command)); await process.StandardInput.FlushAsync();
        var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return JsonSerializer.Deserialize<JsonElement>(line!);
    }
    public Task ConnectAsync() => Client.ConnectAsync(new Preferences { Server = Url }, "test-password");
    public static async Task UntilAsync(Func<bool> condition)
    {
        var timeout = Stopwatch.StartNew();
        while (!condition()) { if (timeout.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("Expected state did not arrive."); await Task.Delay(25); }
    }
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        try { await CommandAsync(new { action = "close" }); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { if (!process.HasExited) process.Kill(true); }
        process.Dispose();
        try { Directory.Delete(directory, true); } catch (IOException) { }
    }
}

public sealed class ClientTests
{
    [Fact]
    public async Task LegacyNullPreferencesStillAllowFirstRunSetup()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ngb-settings-" + System.Guid.NewGuid());
        try
        {
            var store = new Store(directory);
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, "settings.json"), """{"server":null,"secret":null,"sendMethod":null,"migrationNotice":null}""");
            var preferences = store.Load("settings.json", () => new Preferences());
            Assert.Equal(0, preferences.Server.Length);
            Assert.Equal(0, preferences.Secret.Length);
            Assert.Equal(0, preferences.MigrationNotice.Length);
            Assert.Equal("apple-script", preferences.SendMethod);
            await store.SaveAsync("settings.json", preferences);
            Assert.Equal("apple-script", store.Load("settings.json", () => new Preferences()).SendMethod);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task ViewingSyncAndLiveMessagesPreserveUnreadWhileFocused()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        fixture.Client.Focused = true;
        await fixture.Client.OpenAsync(fixture.Guid);
        await fixture.Client.SyncAsync();
        var incoming = await fixture.CommandAsync(new { action = "incoming", text = "Keep this unread while viewing" });
        var incomingGuid = incoming.GetProperty("guid").GetString();
        await Fixture.UntilAsync(() => fixture.Client.Snapshot().Messages.Any(message => message.Guid == incomingGuid));
        fixture.Client.Focused = false;
        fixture.Client.Focused = true;
        await fixture.Client.SyncAsync();
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.Empty((await fixture.CommandAsync(new { action = "reads" })).EnumerateArray());
    }
    [Fact]
    public async Task SuccessfulSendClearsManualUnreadEvenWithoutWindowFocus()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        await fixture.Client.MarkUnreadAsync(fixture.Guid);
        await fixture.Client.SendAsync(fixture.Guid, "An intentional reply");
        await Fixture.UntilAsync(() => fixture.Log.Report().Contains("read-sent"));
        await fixture.Client.SyncAsync();
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.NotEmpty((await fixture.CommandAsync(new { action = "reads" })).EnumerateArray());
    }
    [Fact]
    public async Task FailedSendPreservesUnreadAndDoesNotRequestRead()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        await fixture.CommandAsync(new { action = "fail-sends", value = true });
        await Assert.ThrowsAsync<IOException>(() => fixture.Client.SendAsync(fixture.Guid, "Unconfirmed reply"));
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.Empty((await fixture.CommandAsync(new { action = "reads" })).EnumerateArray());
    }
    [Fact]
    public async Task ReadSyncFailureDoesNotTurnASuccessfulSendIntoASendFailure()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        await fixture.CommandAsync(new { action = "fail-reads", value = true });
        await fixture.Client.SendAsync(fixture.Guid, "Confirmed reply");
        await Fixture.UntilAsync(() => fixture.Log.Report().Contains("read-retry"));
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.Single((await fixture.CommandAsync(new { action = "received" })).EnumerateArray());
        Assert.Contains("Read locally", fixture.Client.Snapshot().Error);
    }
    [Fact]
    public async Task ExplicitReadUpdatesTheMacAndLocalUnreadStatus()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        fixture.Client.Focused = true;
        await fixture.Client.OpenAsync(fixture.Guid);
        await fixture.Client.ReadAsync(fixture.Guid);
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
        var reads = await fixture.CommandAsync(new { action = "reads" });
        Assert.NotEmpty(reads.EnumerateArray());
        await fixture.Client.SyncAsync();
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
    }
    [Fact]
    public async Task ExplicitReadStillUpdatesServerWhenLocalUnreadIndicatorIsMissing()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        fixture.Client.Cache.Unread.Clear();
        fixture.Client.Focused = true;
        await fixture.Client.OpenAsync(fixture.Guid);
        await fixture.Client.ReadAsync(fixture.Guid);
        Assert.Contains(fixture.Guid, (await fixture.CommandAsync(new { action = "reads" })).EnumerateArray().Select(x => x.GetString()));
        await fixture.Client.SyncAsync();
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
    }
    [Fact]
    public async Task AcknowledgedReadRetriesUntilRestReflectsItEvenAfterLiveReadEvent()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.CommandAsync(new { action = "acknowledge-reads-only", value = true });
        await fixture.ConnectAsync();
        fixture.Client.Focused = true;
        await fixture.Client.OpenAsync(fixture.Guid);
        await fixture.Client.ReadAsync(fixture.Guid);
        fixture.Client.Focused = false;
        await fixture.Client.SyncAsync();
        Assert.True(fixture.Client.Cache.ReadStates[fixture.Guid].LocalOnly);
        var before = (await fixture.CommandAsync(new { action = "reads" })).GetArrayLength();
        fixture.Client.Cache.ReadStates[fixture.Guid].SentAt = DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds();
        await fixture.CommandAsync(new { action = "acknowledge-reads-only", value = false });
        await fixture.Client.SyncAsync();
        Assert.True((await fixture.CommandAsync(new { action = "reads" })).GetArrayLength() > before);
        await fixture.Client.SyncAsync();
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.False(fixture.Client.Cache.ReadStates.ContainsKey(fixture.Guid));
    }
    [Fact]
    public async Task NewUnseenMessageBlocksRetryOfAcknowledgedButUnreflectedRead()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.CommandAsync(new { action = "acknowledge-reads-only", value = true });
        await fixture.ConnectAsync();
        fixture.Client.Focused = true;
        await fixture.Client.OpenAsync(fixture.Guid);
        await fixture.Client.ReadAsync(fixture.Guid);
        fixture.Client.Focused = false;
        var before = (await fixture.CommandAsync(new { action = "reads" })).GetArrayLength();
        await fixture.CommandAsync(new { action = "incoming", text = "Still unread on another device", emit = false });
        fixture.Client.Cache.ReadStates[fixture.Guid].SentAt = DateTimeOffset.UtcNow.AddSeconds(-6).ToUnixTimeMilliseconds();
        await fixture.Client.SyncAsync();
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.Equal(before, (await fixture.CommandAsync(new { action = "reads" })).GetArrayLength());
    }
    [Fact]
    public async Task DirectChatGuidUnreadResponsesRecoverBothUnreadAndReadWithoutLiveEvents()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.CommandAsync(new { action = "direct-unread", value = true });
        await fixture.ConnectAsync();
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        await fixture.CommandAsync(new { action = "read-status", read = true, emit = false });
        await fixture.Client.SyncAsync();
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
        await fixture.CommandAsync(new { action = "read-status", read = false, emit = false });
        await fixture.Client.SyncAsync();
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
    }
    [Fact]
    public async Task FailedReadRetriesAfterSwitchingAwayAndPreservesNewUnread()
    {
        await using var fixture = await Fixture.StartAsync(); await fixture.ConnectAsync();
        await fixture.CommandAsync(new { action = "fail-reads", value = true });
        fixture.Client.Focused = true; await fixture.Client.OpenAsync(fixture.Guid);
        await fixture.Client.ReadAsync(fixture.Guid);
        Assert.True(fixture.Client.Cache.ReadStates[fixture.Guid].LocalOnly);
        fixture.Client.Focused = false;
        await fixture.CommandAsync(new { action = "fail-reads", value = false });
        await fixture.Client.SyncAsync();
        await Fixture.UntilAsync(() => !fixture.Client.Cache.ReadStates.TryGetValue(fixture.Guid, out var state) || !state.LocalOnly);
        await fixture.CommandAsync(new { action = "incoming", text = "Fresh incoming", emit = false });
        await fixture.Client.SyncAsync();
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
    }
    [Fact]
    public async Task RealSocketIoDeliversOnceAndStandardSendingPreservesUnicode()
    {
        await using var fixture = await Fixture.StartAsync();
        var count = 0; fixture.Client.Notification += _ => Interlocked.Increment(ref count);
        await fixture.ConnectAsync(); await Task.Delay(400);
        var incoming = await fixture.CommandAsync(new { action = "incoming", text = "Live event 💬" });
        var guid = incoming.GetProperty("guid").GetString();
        await Fixture.UntilAsync(() => fixture.Client.Cache.Histories.GetValueOrDefault(fixture.Guid)?.Any(m => m.Guid == guid) == true);
        await fixture.Client.SyncAsync();
        Assert.Equal(1, count);
        await fixture.Client.SendAsync(fixture.Guid, "Dictated café — 💬");
        var received = await fixture.CommandAsync(new { action = "received" });
        Assert.Equal("Dictated café — 💬", received[0].GetProperty("message").GetString());
        Assert.Equal("apple-script", received[0].GetProperty("method").GetString());
    }
    [Theory]
    [InlineData(6, 0)]
    [InlineData(1, 1)]
    public async Task StaleSyncCursorOnlyNotifiesForRecentMessages(int ageMinutes, int expectedNotifications)
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        fixture.Client.Cache.Cursor = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeMilliseconds();
        var count = 0;
        fixture.Client.Notification += notification =>
        {
            if (notification.Body == "Recovered while syncing") Interlocked.Increment(ref count);
        };
        var message = new Message
        {
            Guid = "recovered-message", ChatGuid = fixture.Guid, Text = "Recovered while syncing",
            DateCreated = DateTimeOffset.UtcNow.AddMinutes(-ageMinutes).ToUnixTimeMilliseconds()
        };
        fixture.Client.Accept(message, updateUnread: false);
        fixture.Client.Accept(message, updateUnread: false);
        Assert.Equal(expectedNotifications, count);
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.Single(fixture.Client.Cache.Histories[fixture.Guid], m => m.Guid == message.Guid);
    }
    [Fact]
    public async Task GroupNotificationsIdentifyTheMessageAndReactionSender()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        var group = new Chat { Guid = "synthetic-notification-group", DisplayName = "Weekend plans", Participants = [new("alex@example.test"), new("sam@example.test")] };
        fixture.Client.Cache.Chats.Add(group);
        fixture.Client.Cache.Contacts[Model.AddressKey("sam@example.test")] = "Sam";
        var notices = new List<IncomingNotification>();
        fixture.Client.Notification += notices.Add;
        foreach (var message in new[]
        {
            new Message { Guid = "group-text", Text = "See you soon" },
            new Message { Guid = "group-attachment", Attachments = [new Attachment { Guid = "photo", MimeType = "image/jpeg" }] },
            new Message { Guid = "group-heart", Text = "\uFFFC", AssociatedMessageType = 2000, AssociatedMessageGuid = "target" },
            new Message { Guid = "group-custom-reaction", AssociatedMessageType = 2006, AssociatedMessageEmoji = "🎉", AssociatedMessageGuid = "target" },
            new Message { Guid = "group-removed-reaction", AssociatedMessageType = 3000, AssociatedMessageGuid = "target" },
            new Message { Guid = "group-text-reaction", Text = "Loved “See you soon”" }
        })
        {
            fixture.Client.Accept(message with { ChatGuid = group.Guid, Handle = new("sam@example.test"), DateCreated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        }
        Assert.Equal(6, notices.Count);
        Assert.All(notices, notice => { Assert.Equal("Sam", notice.Sender); Assert.Equal("Weekend plans", notice.Title); Assert.Equal(group.Guid, notice.ChatGuid); });
        Assert.Equal(new[] { "See you soon", "Attachment", "Reacted ❤️", "Reacted 🎉", "Removed a ❤️ reaction", "Loved “See you soon”" }, notices.Select(notice => notice.Body));
    }
    [Fact]
    public async Task GroupNotificationsUseAnAddressOrExplicitUnknownParticipantWhenContactIsMissing()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        var group = new Chat { Guid = "synthetic-unknown-group", Style = 43 };
        fixture.Client.Cache.Chats.Add(group);
        var notices = new List<IncomingNotification>();
        fixture.Client.Notification += notices.Add;
        fixture.Client.Accept(new Message { Guid = "unknown-contact", ChatGuid = group.Guid, Handle = new("unknown@example.test"), Text = "Hello", DateCreated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        fixture.Client.Accept(new Message { Guid = "missing-handle", ChatGuid = group.Guid, Text = "Hello", DateCreated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        Assert.Equal("unknown@example.test", notices[0].Sender);
        Assert.Equal("Unknown participant", notices[1].Sender);
    }
    [Fact]
    public async Task DirectNotificationsRetainTheirContactTitleAndBody()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.ConnectAsync();
        IncomingNotification? notice = null;
        fixture.Client.Notification += value => notice = value;
        fixture.Client.Accept(new Message { Guid = "direct-sender", ChatGuid = fixture.Guid, Handle = new("sam@example.test"), Text = "Hello", DateCreated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        Assert.NotNull(notice);
        Assert.Null(notice.Sender);
        Assert.Equal("Hello", notice.Body);
        Assert.Equal(Model.Title(fixture.Client.Cache.Chats.Single(chat => chat.Guid == fixture.Guid), fixture.Client.Cache.Contacts), notice.Title);
    }
    [Fact]
    public async Task FailedSendIsNotRetriedAndDraftSurvivesRestart()
    {
        await using var fixture = await Fixture.StartAsync(); await fixture.ConnectAsync();
        fixture.Client.Draft(fixture.Guid, "Keep this draft");
        await fixture.CommandAsync(new { action = "fail-sends", value = true });
        await Assert.ThrowsAsync<IOException>(() => fixture.Client.SendAsync(fixture.Guid, "Keep this draft"));
        await fixture.Client.SyncAsync();
        Assert.Equal(1, (await fixture.CommandAsync(new { action = "received" })).GetArrayLength());
        Assert.Equal("Keep this draft", fixture.Client.Draft(fixture.Guid));
        var directory = Path.Combine(Path.GetTempPath(), "ngb-restart-" + System.Guid.NewGuid());
        try
        {
            var store = new Store(directory); await store.SaveAsync("cache.json", fixture.Client.Cache);
            using var restored = new MessagingClient(store, new(), _ => Task.FromResult(""));
            Assert.Equal("Keep this draft", restored.Draft(fixture.Guid));
            Assert.Contains(fixture.Guid, restored.Snapshot().Unread);
        }
        finally { Directory.Delete(directory, true); }
    }
    [Fact]
    public async Task ContactPhotosAndMissingLiveReadEventRecoverOverRest()
    {
        await using var fixture = await Fixture.StartAsync(); await fixture.ConnectAsync();
        await Fixture.UntilAsync(() => fixture.Client.Snapshot().Contacts.Count == 2);
        Assert.Equal("Jamie Rivera", Model.Name("+15551234567", fixture.Client.Snapshot().Contacts));
        Assert.Equal("synthetic-photo.png", Model.Photo("+1 (555) 123-4567", fixture.Client.Snapshot().ContactPhotos));
        await fixture.CommandAsync(new { action = "read-status", read = true, emit = false });
        await fixture.Client.SyncAsync();
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
    }
    [Fact]
    public async Task NavigationDuringSlowHistoryCannotReadThePreviousConversation()
    {
        await using var fixture = await Fixture.StartAsync(); await fixture.ConnectAsync();
        await fixture.CommandAsync(new { action = "delay-history", value = 300 });
        fixture.Client.Focused = true;
        var opening = fixture.Client.OpenAsync(fixture.Guid);
        await Task.Delay(25);
        fixture.Client.Select("iMessage;-;alex@example.test");
        await opening;
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.DoesNotContain(fixture.Guid, (await fixture.CommandAsync(new { action = "reads" })).EnumerateArray().Select(x => x.GetString()));
        fixture.Client.Focused = false; await fixture.Client.OpenAsync(fixture.Guid);
        fixture.Client.Focused = true;
        var syncing = fixture.Client.SyncAsync();
        await Task.Delay(100);
        fixture.Client.Select("iMessage;-;alex@example.test");
        await syncing;
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.DoesNotContain(fixture.Guid, (await fixture.CommandAsync(new { action = "reads" })).EnumerateArray().Select(x => x.GetString()));
    }
    [Fact]
    public async Task ExplicitManualUnreadEventSurvivesViewingUntilExplicitRead()
    {
        await using var fixture = await Fixture.StartAsync(); await fixture.ConnectAsync();
        fixture.Client.Focused = true; await fixture.Client.OpenAsync(fixture.Guid);
        fixture.Client.Focused = false;
        await fixture.CommandAsync(new { action = "manual-unread-event" });
        await Fixture.UntilAsync(() => fixture.Client.Snapshot().Unread.Contains(fixture.Guid));
        await fixture.Client.SyncAsync();
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        fixture.Client.Focused = true; await fixture.Client.OpenAsync(fixture.Guid);
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        await fixture.Client.ReadAsync(fixture.Guid);
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
    }
    [Fact]
    public async Task MultipleContactPhotosAndAuthoritativeGroupIconLoadAndRemovalRecovers()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.CommandAsync(new { action = "photos" });
        await fixture.ConnectAsync();
        await Fixture.UntilAsync(() => fixture.Client.Snapshot().GroupPhotos.ContainsKey("test-group") && fixture.Client.Snapshot().Contacts.Count == 3);
        Assert.Equal("synthetic-photo.png", Model.Photo("+15551234567", fixture.Client.Snapshot().ContactPhotos));
        Assert.Equal("synthetic-photo.png", Model.Photo("taylor@example.test", fixture.Client.Snapshot().ContactPhotos));
        Assert.Equal("synthetic-photo.png", fixture.Client.Snapshot().GroupPhotos["test-group"]);
        await fixture.CommandAsync(new { action = "remove-group-icon" });
        await fixture.Client.RefreshPhotosAsync();
        Assert.DoesNotContain("test-group", fixture.Client.Snapshot().GroupPhotos.Keys);
    }
    [Fact]
    public async Task DiagnosticsNeverExposeCredentialsOrConversationContent()
    {
        await using var fixture = await Fixture.StartAsync(); await fixture.ConnectAsync();
        var report = fixture.Log.Report();
        Assert.DoesNotContain("test-password", report); Assert.DoesNotContain("See you", report);
        Assert.DoesNotContain(fixture.Url, report); Assert.DoesNotContain(fixture.Guid, report);
    }
    [Fact]
    public async Task BackgroundReadRetryDoesNotReadANewUnseenMessage()
    {
        await using var fixture = await Fixture.StartAsync(); await fixture.ConnectAsync();
        await fixture.CommandAsync(new { action = "fail-reads", value = true });
        fixture.Client.Focused = true; await fixture.Client.OpenAsync(fixture.Guid);
        await fixture.Client.ReadAsync(fixture.Guid);
        fixture.Client.Focused = false;
        var before = (await fixture.CommandAsync(new { action = "reads" })).GetArrayLength();
        await fixture.CommandAsync(new { action = "incoming", text = "Do not mark this unseen message read", emit = false });
        await fixture.CommandAsync(new { action = "fail-reads", value = false });
        await fixture.Client.SyncAsync();
        Assert.Contains(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.Equal(before, (await fixture.CommandAsync(new { action = "reads" })).GetArrayLength());
        fixture.Client.Focused = true; await fixture.Client.ReadAsync(fixture.Guid);
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
    }
    [Fact]
    public async Task PartialDeliveryReceiptKeepsOriginalMessageTextAndDate()
    {
        await using var fixture = await Fixture.StartAsync(); await fixture.ConnectAsync();
        await fixture.Client.OpenAsync(fixture.Guid);
        var original = fixture.Client.Snapshot().Messages[0];
        fixture.Client.ApplyUpdate(JsonSerializer.SerializeToElement(new { guid = original.Guid, dateDelivered = 123L }));
        var updated = fixture.Client.Snapshot().Messages.Single(m => m.Guid == original.Guid);
        Assert.Equal(original.Text, updated.Text); Assert.Equal(original.DateCreated, updated.DateCreated); Assert.Equal(123, updated.DateDelivered);
    }
    [Fact]
    public async Task MissingPrivateApiReadsLocallyAndRetriesWhenCapabilityAppears()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.CommandAsync(new { action = "private-api", value = false });
        await fixture.ConnectAsync(); fixture.Client.Focused = true;
        await fixture.Client.OpenAsync(fixture.Guid);
        await fixture.Client.ReadAsync(fixture.Guid);
        Assert.DoesNotContain(fixture.Guid, fixture.Client.Snapshot().Unread);
        Assert.Empty((await fixture.CommandAsync(new { action = "reads" })).EnumerateArray());
        await fixture.CommandAsync(new { action = "private-api", value = true });
        await fixture.Client.SyncAsync();
        Assert.NotEmpty((await fixture.CommandAsync(new { action = "reads" })).EnumerateArray());
    }
    [Fact]
    public void AlreadyReadIncomingMessageDoesNotMarkUnreadOrNotify()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ngb-read-event-" + System.Guid.NewGuid());
        using var client = new MessagingClient(new(directory), new(), _ => Task.FromResult(""));
        client.Cache.Cursor = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds();
        var notifications = 0;
        client.Notification += _ => notifications++;
        client.Accept(new Message { Guid = "already-read", ChatGuid = "a", IsRead = true, DateCreated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        Assert.Empty(client.Snapshot().Unread);
        Assert.Equal(0, notifications);
        Assert.Single(client.Cache.Histories["a"]);
    }
    [Fact]
    public void SameTimestampIncomingMessageIsNotHiddenByLocalReadCutoff()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ngb-cutoff-" + System.Guid.NewGuid());
        using var client = new MessagingClient(new(directory), new(), _ => Task.FromResult(""));
        client.Cache.ReadStates["a"] = new ReadState { Through = 100, Guids = ["old"], LocalOnly = true };
        client.Accept(new Message { Guid = "new", ChatGuid = "a", DateCreated = 100 }, false);
        Assert.Contains("a", client.Snapshot().Unread);
    }
    [Fact]
    public void ValidationAndPhotoAliasesAreSafe()
    {
        Assert.Throws<ArgumentException>(() => Model.NormalizeServer("https://user:pass@host"));
        Assert.Throws<ArgumentException>(() => Model.NormalizeServer("file:///tmp/test"));
        Assert.Throws<ArgumentException>(() => Model.NormalizeServer("https://host/?password=x"));
        Assert.Equal("https://host", Model.NormalizeServer("https://host/api/v1/"));
        Assert.Contains("phone:5551234567", Model.AddressKeys("+1 (555) 123-4567"));
        Assert.DoesNotContain("phone:5551234567", Model.AddressKeys("+44 5551234567"));
        Assert.Equal("email:alex@example.test", Model.AddressKeys("mailto:Alex@Example.Test")[0]);
    }
    [Fact]
    public async Task AtomicCacheRecoversAfterCorruption()
    {
        var directory = Path.Combine(Path.GetTempPath(), "ngb-store-" + System.Guid.NewGuid());
        try
        {
            var store = new Store(directory); await store.SaveAsync("cache.json", new ClientCache { Drafts = new() { ["a"] = "hello" } });
            Assert.Equal("hello", store.Load("cache.json", () => new ClientCache()).Drafts["a"]);
            await File.WriteAllTextAsync(Path.Combine(directory, "cache.json"), "broken");
            Assert.Empty(store.Load("cache.json", () => new ClientCache()).Chats);
        }
        finally { Directory.Delete(directory, true); }
    }
}
