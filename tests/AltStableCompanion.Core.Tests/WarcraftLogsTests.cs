using System.Net;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using AltStableCompanion.Core;
using Xunit;

namespace AltStableCompanion.Core.Tests;

/// <summary>A Warcraft Logs that answers by path: a token, then GraphQL. Made-up ids only.</summary>
internal static class FakeLogs
{
    public const string Token = "wcl-tok-0123456789";
    public const string Secret = "wcl-s3cret-0123456789abcdef";
    public static readonly WarcraftLogsClient Client = new("9f1e-client-77", Secret);

    public static bool IsToken(HttpRequestMessage r) => r.RequestUri!.AbsolutePath == "/oauth/token";

    public static HttpResponseMessage TokenOk() =>
        FakeBattleNet.Json($"{{\"token_type\":\"Bearer\",\"expires_in\":31104000,\"access_token\":\"{Token}\"}}");

    /// <summary>The test query's answer: a made-up zone for each of two of Forever's raids, a frozen one, and one not a raid of Forever.</summary>
    public const string Zones =
        "{\"data\":{\"rateLimitData\":{\"limitPerHour\":3000,\"pointsSpentThisHour\":12.4,\"pointsResetIn\":2460},"
        + "\"worldData\":{\"expansions\":[{\"id\":5,\"name\":\"Forever\",\"zones\":["
        + "{\"id\":9001,\"name\":\"Barrow Deeps\",\"frozen\":false,"
        + "\"encounters\":[{\"id\":801,\"name\":\"Boss One\"},{\"id\":802,\"name\":\"Boss Two\"},{\"name\":\"no id\"}],\"brackets\":{\"min\":1}},"
        + "{\"id\":9002,\"name\":\"Onyxia\",\"frozen\":true,\"encounters\":[{\"id\":803,\"name\":\"Onyxia\"}]},"
        + "{\"id\":9003,\"name\":\"Somewhere Else\",\"frozen\":false,\"encounters\":[]},"
        + "{\"name\":\"no id\"}]},"
        + "{\"id\":6,\"zones\":[{\"id\":9004,\"name\":\"Onyxia\",\"frozen\":true}]},"
        + "{\"id\":7,\"name\":\"no zones\"}]}}}";

    public static string Body(HttpRequestMessage r) => r.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
}

public class WarcraftLogsApiTests
{
    private static WarcraftLogsApi Api(FakeCdn cdn) => new(() => cdn, "1.6.0", () => DateTimeOffset.UtcNow);
    private static bool Always() => true;

    [Fact]
    public async Task A_token_with_basic_auth_then_the_query_with_the_bearer_each_to_its_own_endpoint()
    {
        string? tokenForm = null, query = null, contentType = null;
        var cdn = new FakeCdn
        {
            Respond = r =>
            {
                if (FakeLogs.IsToken(r)) { tokenForm = FakeLogs.Body(r); return FakeLogs.TokenOk(); }
                query = FakeLogs.Body(r);
                contentType = r.Content!.Headers.ContentType?.MediaType;
                return FakeBattleNet.Json(FakeLogs.Zones);
            },
        };
        var test = await Api(cdn).TestAsync(FakeLogs.Client, Always, default);

        Assert.Equal(WarcraftLogsStatus.Ok, test.Status);
        Assert.Equal("https://forever.warcraftlogs.com/oauth/token", cdn.Requests[0].Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("9f1e-client-77:" + FakeLogs.Secret)), cdn.Auth[0]);
        Assert.Equal("grant_type=client_credentials", tokenForm);
        Assert.Equal("https://forever.warcraftlogs.com/api/v2/client", cdn.Requests[1].Url);
        Assert.Equal("Bearer " + FakeLogs.Token, cdn.Auth[1]);
        Assert.Equal("application/json", contentType);
        Assert.Equal(WarcraftLogsApi.TestQuery, JsonDocument.Parse(query!).RootElement.GetProperty("query").GetString());
        Assert.StartsWith("AltStableCompanion/1.6.0", cdn.Requests[1].Agent);
        // Nothing secret anywhere but its own header.
        Assert.DoesNotContain(FakeLogs.Secret, query);
        Assert.DoesNotContain(FakeLogs.Secret, tokenForm);
    }

    [Fact]
    public async Task The_test_reads_the_points_and_the_zones_skipping_what_it_cannot_use()
    {
        var cdn = new FakeCdn { Respond = r => FakeLogs.IsToken(r) ? FakeLogs.TokenOk() : FakeBattleNet.Json(FakeLogs.Zones) };
        var test = await Api(cdn).TestAsync(FakeLogs.Client, Always, default);

        Assert.Equal(new WarcraftLogsRate(3000, 12.4, 2460), test.Rate);
        Assert.Equal([9001, 9002, 9003, 9004], test.Zones!.Select(z => z.Id));
        var barrow = test.Zones![0];
        Assert.Equal(("Barrow Deeps", false, "Forever"), (barrow.Name, barrow.Frozen, barrow.Expansion));
        Assert.Equal([new WarcraftLogsEncounter(801, "Boss One"), new WarcraftLogsEncounter(802, "Boss Two")], barrow.Encounters);
        Assert.True(test.Zones![1].Frozen);
        Assert.Equal("Forever", test.Zones![1].Expansion);
        Assert.Null(test.Zones![3].Expansion);                         // an expansion with no name

        Assert.Equal("Warcraft Logs accepted the client. Points this hour: 13 of 3000 spent, reset in 41 minutes. "
            + "Barrow Deeps: zone 9001, 2 bosses. Hyjal Summit: not listed yet. Onyxia's Lair: zone 9002, 1 boss (frozen); zone 9004, 0 bosses (frozen).",
            WarcraftLogsApi.TestText(test));
    }

    [Fact]
    public async Task A_refused_client_a_spent_hour_and_a_graphql_error_are_each_said()
    {
        var token = HttpStatusCode.Unauthorized;
        var api = HttpStatusCode.OK;
        var body = "{\"errors\":[{\"message\":\"Cannot query field \\\"frozen\\\" on type \\\"Zone\\\".\\nSecond line\"}],\"data\":null}";
        var cdn = new FakeCdn
        {
            Respond = r =>
            {
                if (FakeLogs.IsToken(r)) return token == HttpStatusCode.OK ? FakeLogs.TokenOk() : new HttpResponseMessage(token);
                var answer = api == HttpStatusCode.OK ? FakeBattleNet.Json(body) : new HttpResponseMessage(api);
                if (api == HttpStatusCode.TooManyRequests) answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(600));
                return answer;
            },
        };
        var logs = Api(cdn);

        var refused = await logs.TestAsync(FakeLogs.Client, Always, default);
        Assert.Equal(WarcraftLogsStatus.Refused, refused.Status);
        Assert.Equal("Warcraft Logs refused this client ID or secret.", WarcraftLogsApi.TestText(refused));
        Assert.Equal(1, cdn.Count);                                    // no query without a token

        token = HttpStatusCode.OK;
        var error = await logs.TestAsync(FakeLogs.Client, Always, default);
        Assert.Equal(WarcraftLogsStatus.Failed, error.Status);
        Assert.Equal("the API answered with an error", error.Problem);
        Assert.Equal("Cannot query field \"frozen\" on type \"Zone\". Second line", error.Said);
        Assert.Equal("Warcraft Logs could not be asked: the API answered with an error. It said: Cannot query field \"frozen\" on type \"Zone\". Second line",
            WarcraftLogsApi.TestText(error));

        api = HttpStatusCode.TooManyRequests;
        var spent = await logs.TestAsync(FakeLogs.Client, Always, default);
        Assert.Equal(WarcraftLogsStatus.Spent, spent.Status);
        Assert.Equal(TimeSpan.FromSeconds(600), spent.RetryAfter);
        Assert.Equal("Warcraft Logs says this client's points for the hour are spent; try again in 10 minutes.", WarcraftLogsApi.TestText(spent));

        api = HttpStatusCode.BadGateway;
        Assert.Equal(WarcraftLogsStatus.Busy, (await logs.TestAsync(FakeLogs.Client, Always, default)).Status);
    }

    /// <summary>The 401 measured on 2026-12-09 for a client not opted into the new rate limits.</summary>
    internal const string OptIn = "{\"status\":401,\"error\":\"To use the WoW Forever API, the API key must be opted into the new API rate limits. "
        + "See https://forever.warcraftlogs.com/profile for opt-in.\"}";

    [Fact]
    public async Task A_client_not_opted_into_the_new_limits_is_told_how_and_gets_no_second_token()
    {
        var cdn = new FakeCdn
        {
            Respond = r => FakeLogs.IsToken(r) ? FakeLogs.TokenOk() : FakeBattleNet.Json(OptIn, HttpStatusCode.Unauthorized),
        };
        var test = await Api(cdn).TestAsync(FakeLogs.Client, Always, default);
        Assert.Equal(WarcraftLogsStatus.NotOptedIn, test.Status);
        Assert.Equal(2, cdn.Count);                                    // a token and one query: no new token for this 401
        Assert.Contains("click \"Use New Limits\"", WarcraftLogsApi.TestText(test));
        Assert.Contains("https://forever.warcraftlogs.com/profile", WarcraftLogsApi.TestText(test));

        // Another 401's body is not taken for it.
        Assert.False(WarcraftLogsApi.OptInAsked(Encoding.UTF8.GetBytes("{\"error\":\"Unauthenticated.\"}")));
        Assert.False(WarcraftLogsApi.OptInAsked(Encoding.UTF8.GetBytes("not json")));
        Assert.False(WarcraftLogsApi.OptInAsked(null));
    }

    [Fact]
    public async Task The_token_is_kept_and_a_401_gets_one_new_one_then_a_second_is_a_refusal()
    {
        var codes = new Queue<HttpStatusCode>([HttpStatusCode.OK, HttpStatusCode.Unauthorized, HttpStatusCode.OK,
            HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized]);
        var cdn = new FakeCdn
        {
            Respond = r => FakeLogs.IsToken(r) ? FakeLogs.TokenOk()
                : codes.Dequeue() is var code && code == HttpStatusCode.OK ? FakeBattleNet.Json(FakeLogs.Zones) : new HttpResponseMessage(code),
        };
        var api = Api(cdn);
        int Tokens() { lock (cdn.Requests) return cdn.Requests.Count(q => q.Url.EndsWith("/oauth/token", StringComparison.Ordinal)); }

        Assert.Equal(WarcraftLogsStatus.Ok, (await api.QueryAsync(FakeLogs.Client, "{a}", Always, default)).Status);
        Assert.Equal(1, Tokens());
        Assert.Equal(WarcraftLogsStatus.Ok, (await api.QueryAsync(FakeLogs.Client, "{a}", Always, default)).Status);
        Assert.Equal(2, Tokens());                                     // the 401's new token
        Assert.Equal(WarcraftLogsStatus.Refused, (await api.QueryAsync(FakeLogs.Client, "{a}", Always, default)).Status);
        Assert.Equal(3, Tokens());
        Assert.Equal(8, cdn.Count);
    }

    [Fact]
    public async Task A_token_asked_for_while_the_client_is_forgotten_is_not_kept_and_nothing_is_sent_once_not_current()
    {
        WarcraftLogsApi? api = null;
        var tokens = 0;
        var cdn = new FakeCdn
        {
            Respond = r =>
            {
                if (!FakeLogs.IsToken(r)) return FakeBattleNet.Json(FakeLogs.Zones);
                if (++tokens == 1) api!.Forget();                      // removed while the first token was on its way
                return FakeLogs.TokenOk();
            },
        };
        api = Api(cdn);
        Assert.Equal(WarcraftLogsStatus.NotAsked, (await api.QueryAsync(FakeLogs.Client, "{a}", Always, default)).Status);
        Assert.Equal(1, cdn.Count);
        Assert.Equal(WarcraftLogsStatus.Ok, (await api.QueryAsync(FakeLogs.Client, "{a}", Always, default)).Status);
        Assert.Equal(2, tokens);

        var asked = 0;
        Assert.Equal(WarcraftLogsStatus.NotAsked, (await api.QueryAsync(FakeLogs.Client, "{a}", () => ++asked == 1, default)).Status);
        Assert.Equal(3, cdn.Count);                                    // the held token, and no query
        Assert.Equal(WarcraftLogsStatus.NotAsked, (await api.QueryAsync(FakeLogs.Client, "{a}", () => false, default)).Status);
        Assert.Equal(3, cdn.Count);
    }

    [Fact]
    public async Task A_token_across_the_cut_of_a_long_error_leaves_no_part_of_it()
    {
        var said = new string('x', 190) + " " + FakeLogs.Token + " and more";
        var cdn = new FakeCdn
        {
            Respond = r => FakeLogs.IsToken(r) ? FakeLogs.TokenOk()
                : FakeBattleNet.Json(JsonSerializer.Serialize(new { errors = new[] { new { message = said } } })),
        };
        var error = await Api(cdn).TestAsync(FakeLogs.Client, Always, default);
        Assert.Equal(new string('x', 190) + " [hidden] ...", error.Said);         // cut at 200
        Assert.DoesNotContain(FakeLogs.Token[..6], error.Said);
    }

    [Fact]
    public async Task A_429_whose_body_stalls_is_still_a_spent_hour_with_its_wait()
    {
        var cdn = new FakeCdn
        {
            Respond = r =>
            {
                if (FakeLogs.IsToken(r)) return FakeLogs.TokenOk();
                var answer = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StreamContent(new StalledStream()) };
                answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(600));
                return answer;
            },
        };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var spent = await Api(cdn).TestAsync(FakeLogs.Client, Always, default);
        Assert.Equal(WarcraftLogsStatus.Spent, spent.Status);
        Assert.Equal(TimeSpan.FromSeconds(600), spent.RetryAfter);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "a 429's body is not read");
    }

    [Fact]
    public async Task An_error_body_that_stalls_or_breaks_leaves_the_status_and_its_wait()
    {
        foreach (var content in new HttpContent[] { new StreamContent(new StalledStream()), new StreamContent(new StalledStream(broken: true)) })
        {
            var cdn = new FakeCdn
            {
                Respond = _ =>
                {
                    var answer = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = content };
                    answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
                    return answer;
                },
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, WarcraftLogsApi.ApiUrl);
            var (code, body, retry, problem) = await ApiHttp.SendAsync(() => cdn, "1.6.0", request, 1024, TimeSpan.FromMilliseconds(300), default, errorBodyOn: 401);
            Assert.Equal((401, null, TimeSpan.FromSeconds(120), null), (code, body, retry, problem));
        }
    }

    /// <summary>A body that never comes (until the read is cancelled), or breaks.</summary>
    private sealed class StalledStream(bool broken = false) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            if (broken) throw new IOException("the connection broke");
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
    }

    [Fact]
    public void A_raid_is_found_whatever_its_apostrophe_case_or_spacing()
    {
        WarcraftLogsZone Z(int id, string name) => new(id, name, false, null, []);
        var zones = new[] { Z(1, "onyxia\u2019s  lair"), Z(2, "Onyxia's Lair"), Z(3, "Onyxias Lair"), Z(4, "ONYXIA"), Z(5, "Onyxia Lair") };
        Assert.Equal([1, 2, 4], WarcraftLogsApi.ZonesNamed(zones, WarcraftLogsApi.ForeverRaids.Single(r => r.Raid == "Onyxia's Lair").Zones).Select(z => z.Id));
    }
}

public class WarcraftLogsClientStoreTests
{
    [Fact]
    public void The_client_is_kept_encrypted_in_its_own_file_read_back_and_removed()
    {
        using var t = new TempInstall();
        var dir = Path.Combine(t.Root, "data");
        Assert.Null(WarcraftLogsClientStore.Load(dir, out var none));
        Assert.False(none);

        WarcraftLogsClientStore.Save(dir, FakeLogs.Client);
        BlizzardClientStore.Save(dir, FakeBattleNet.Client);
        Assert.NotEqual(BlizzardClientStore.PathIn(dir), WarcraftLogsClientStore.PathIn(dir));
        var bytes = Encoding.UTF8.GetString(File.ReadAllBytes(WarcraftLogsClientStore.PathIn(dir)));
        Assert.DoesNotContain(FakeLogs.Secret, bytes);
        Assert.DoesNotContain("9f1e-client-77", bytes);
        Assert.Equal(FakeLogs.Client, WarcraftLogsClientStore.Load(dir, out var unreadable));
        Assert.False(unreadable);
        Assert.Equal(FakeBattleNet.Client, BlizzardClientStore.Load(dir, out _));

        // Each its own key: one client's file is not the other's.
        File.Copy(BlizzardClientStore.PathIn(dir), WarcraftLogsClientStore.PathIn(dir), overwrite: true);
        Assert.Null(WarcraftLogsClientStore.Load(dir, out unreadable));
        Assert.True(unreadable);

        WarcraftLogsClientStore.Remove(dir);
        Assert.False(File.Exists(WarcraftLogsClientStore.PathIn(dir)));
        Assert.True(File.Exists(BlizzardClientStore.PathIn(dir)));
        WarcraftLogsClientStore.Remove(dir);                           // not there: no error
        WarcraftLogsClientStore.Remove(Path.Combine(t.Root, "nowhere"));
    }

    [Fact]
    public void A_client_file_this_user_cannot_see_is_still_deleted()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var t = new TempInstall();
        var dir = Path.Combine(t.Root, "data");
        WarcraftLogsClientStore.Save(dir, FakeLogs.Client);
        var file = WarcraftLogsClientStore.PathIn(dir);
        using (Acl.Deny(dir, FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes))
        using (Acl.Deny(file, FileSystemRights.ReadAttributes | FileSystemRights.ReadData | FileSystemRights.ReadExtendedAttributes))
        {
            Assert.False(File.Exists(file));                           // what File.Exists says of it
            WarcraftLogsClientStore.Remove(dir);
        }
        Assert.False(File.Exists(file));
    }
}

/// <summary>A deny rule for this Windows user on a file or folder, lifted on Dispose (Windows only).</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class Acl : IDisposable
{
    private readonly string _path;
    private readonly FileSystemAccessRule _rule;

    private Acl(string path, FileSystemRights rights)
    {
        _path = path;
        _rule = new FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!, rights, AccessControlType.Deny);
        Change(s => s.AddAccessRule(_rule));
    }

    public static Acl Deny(string path, FileSystemRights rights) => new(path, rights);

    public void Dispose()
    {
        try
        {
            Change(s => s.RemoveAccessRule(_rule));
        }
        catch (FileNotFoundException)
        {
            // Deleted meanwhile: its rule went with it.
        }
    }

    private void Change(Action<FileSystemSecurity> change)
    {
        if (Directory.Exists(_path))
        {
            var d = new DirectoryInfo(_path);
            var s = d.GetAccessControl();
            change(s);
            d.SetAccessControl(s);
        }
        else
        {
            var f = new FileInfo(_path);
            var s = f.GetAccessControl();
            change(s);
            f.SetAccessControl(s);
        }
    }
}

public class WarcraftLogsControllerTests
{
    private static Controller Started(TempInstall t, FakeCdn cdn, bool saved = false, bool restart = false)
    {
        var data = ArmoryWorkerTests.Data(t);
        if (saved) WarcraftLogsClientStore.Save(data, FakeLogs.Client);
        if (!restart) new Settings { Started = true, WowFlavorDir = t.Install.FlavorDir, Armory = false }.Save(data);
        var c = new Controller(new StartupOptions(DataDir: data), () => throw new InvalidOperationException("detection was used"), logsHttp: () => cdn);
        c.Start();
        return c;
    }

    [Fact]
    public async Task Save_and_test_a_client_nothing_sent_before_test_and_nothing_secret_in_the_log_or_diagnostics()
    {
        using var t = new TempInstall();
        var cdn = new FakeCdn { Respond = r => FakeLogs.IsToken(r) ? FakeLogs.TokenOk() : FakeBattleNet.Json(FakeLogs.Zones) };
        using var c = Started(t, cdn);
        Assert.Equal(ApiClientState.None, c.Current.WarcraftLogsClient);
        Assert.Equal("No client is saved.", await c.TestWarcraftLogsClientAsync());

        Assert.NotNull(c.SetWarcraftLogsClient("9f1e-client-77", "  "));
        Assert.Null(c.SetWarcraftLogsClient(" 9f1e-client-77 ", FakeLogs.Secret + " "));
        Assert.Equal(FakeLogs.Client, WarcraftLogsClientStore.Load(ArmoryWorkerTests.Data(t), out _));
        Assert.Equal(ApiClientState.Saved, c.Current.WarcraftLogsClient);
        Thread.Sleep(300);
        Assert.Equal(0, cdn.Count);                                    // saving sends nothing

        Assert.StartsWith("Warcraft Logs accepted the client.", await c.TestWarcraftLogsClientAsync());
        Assert.Equal(2, cdn.Count);

        var log = File.ReadAllText(c.LogPath);
        Assert.Contains("warcraft logs: Barrow Deeps: zone 9001, Forever; encounters Boss One (801), Boss Two (802)", log);
        Assert.DoesNotContain(FakeLogs.Secret, log);
        Assert.DoesNotContain(FakeLogs.Token, log);
        Assert.DoesNotContain("9f1e-client-77", log);

        var text = File.ReadAllText(c.SaveDiagnostics(Path.Combine(t.Root, "out"), t.Root));
        Assert.Contains("Logs:       API client saved", text);
        Assert.DoesNotContain(FakeLogs.Secret, text);
        Assert.DoesNotContain("9f1e-client-77", text);
        Assert.DoesNotContain(FakeLogs.Token, text);
    }

    [Fact]
    public async Task A_saved_client_is_loaded_at_the_start_without_a_request_and_a_refusal_is_said_until_a_test_passes()
    {
        using var t = new TempInstall();
        var refuse = true;
        var optedIn = true;
        var cdn = new FakeCdn
        {
            Respond = r => FakeLogs.IsToken(r) ? (refuse ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : FakeLogs.TokenOk())
                : optedIn ? FakeBattleNet.Json(FakeLogs.Zones) : FakeBattleNet.Json(WarcraftLogsApiTests.OptIn, HttpStatusCode.Unauthorized),
        };
        using var c = Started(t, cdn, saved: true);
        Assert.Equal(ApiClientState.Saved, c.Current.WarcraftLogsClient);
        Thread.Sleep(300);
        Assert.Equal(0, cdn.Count);                                    // a start sends nothing

        Assert.Equal("Warcraft Logs refused this client ID or secret.", await c.TestWarcraftLogsClientAsync());
        Assert.Equal(ApiClientState.Refused, c.Current.WarcraftLogsClient);
        // Granted a token, but not opted in: the client is not refused, only waiting for the opt-in.
        refuse = false;
        optedIn = false;
        Assert.Contains("Use New Limits", await c.TestWarcraftLogsClientAsync());
        Assert.Equal(ApiClientState.Saved, c.Current.WarcraftLogsClient);
        optedIn = true;
        Assert.StartsWith("Warcraft Logs accepted the client.", await c.TestWarcraftLogsClientAsync());
        Assert.Equal(ApiClientState.Saved, c.Current.WarcraftLogsClient);
    }

    [Fact]
    public async Task A_client_removed_while_its_test_is_out_is_not_said_to_pass_and_its_file_is_gone()
    {
        using var t = new TempInstall();
        using var held = new ManualResetEventSlim();
        var cdn = new FakeCdn
        {
            Respond = r =>
            {
                held.Wait(TimeSpan.FromSeconds(10));
                return FakeLogs.IsToken(r) ? FakeLogs.TokenOk() : FakeBattleNet.Json(FakeLogs.Zones);
            },
        };
        using var c = Started(t, cdn, saved: true);
        var test = Task.Run(c.TestWarcraftLogsClientAsync);
        ArmoryWorkerTests.Until(() => cdn.Count == 1, "the token asked for");
        Assert.Null(c.RemoveWarcraftLogsClient());
        held.Set();
        Assert.Equal("The client changed meanwhile: test it again.", await test);
        Assert.Equal(1, cdn.Count);                                    // its token was not kept, and no query was sent
        Assert.False(File.Exists(WarcraftLogsClientStore.PathIn(ArmoryWorkerTests.Data(t))));
        Assert.Equal(ApiClientState.None, c.Current.WarcraftLogsClient);
    }

    [Fact]
    public async Task The_refusal_of_a_client_replaced_while_its_test_was_out_is_not_the_new_clients()
    {
        using var t = new TempInstall();
        using var held = new ManualResetEventSlim();
        var cdn = new FakeCdn
        {
            Respond = r =>
            {
                held.Wait(TimeSpan.FromSeconds(10));
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            },
        };
        using var c = Started(t, cdn, saved: true);
        var test = Task.Run(c.TestWarcraftLogsClientAsync);
        ArmoryWorkerTests.Until(() => cdn.Count == 1, "the token asked for");
        Assert.Null(c.SetWarcraftLogsClient("another-client", "another-secret"));
        held.Set();
        Assert.Equal("The client changed meanwhile: test it again.", await test);
        Assert.Equal(ApiClientState.Saved, c.Current.WarcraftLogsClient);
    }

    [Fact]
    public async Task An_api_error_echoing_the_token_and_the_client_shows_neither_and_its_words_are_not_logged()
    {
        using var t = new TempInstall();
        var said = $"Echoed: Bearer {FakeLogs.Token}, client 9f1e-client-77, secret {FakeLogs.Secret}";
        var cdn = new FakeCdn
        {
            Respond = r => FakeLogs.IsToken(r) ? FakeLogs.TokenOk()
                : FakeBattleNet.Json(JsonSerializer.Serialize(new { errors = new[] { new { message = said } }, data = (object?)null })),
        };
        using var c = Started(t, cdn, saved: true);
        var text = await c.TestWarcraftLogsClientAsync();
        Assert.Equal("Warcraft Logs could not be asked: the API answered with an error. It said: Echoed: Bearer [hidden], client [hidden], secret [hidden]", text);

        var log = File.ReadAllText(c.LogPath);
        Assert.Contains("warcraft logs: the API client was tested: the API answered with an error", log);
        var diagnostics = File.ReadAllText(c.SaveDiagnostics(Path.Combine(t.Root, "out"), t.Root));
        foreach (var hidden in new[] { FakeLogs.Token, FakeLogs.Secret, "9f1e-client-77", "Echoed" })
        {
            Assert.DoesNotContain(hidden, log);
            Assert.DoesNotContain(hidden, diagnostics);
        }
    }

    [Fact]
    public void A_client_file_that_cannot_be_deleted_is_not_said_removed_and_is_not_used_at_the_next_start()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var t = new TempInstall();
        var data = ArmoryWorkerTests.Data(t);
        using (var c = Started(t, new FakeCdn(), saved: true))
        using (DeniedDelete(data))
        {
            Assert.Equal(PassText.WarcraftLogsState(ApiClientState.NotDeleted), c.RemoveWarcraftLogsClient());
            Assert.Equal(ApiClientState.NotDeleted, c.Current.WarcraftLogsClient);
        }
        Assert.True(Settings.Load(data).WarcraftLogsRemoved);
        Assert.True(File.Exists(WarcraftLogsClientStore.PathIn(data)));
        using (var c = Started(t, new FakeCdn(), restart: true))
        {
            Assert.Equal(ApiClientState.None, c.Current.WarcraftLogsClient);   // deleted at this start, never used
            Assert.False(Settings.Load(data).WarcraftLogsRemoved);
            Assert.False(File.Exists(WarcraftLogsClientStore.PathIn(data)));
        }
    }

    [Fact]
    public void A_remove_that_can_neither_delete_the_file_nor_save_the_settings_says_so()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var t = new TempInstall();
        var data = ArmoryWorkerTests.Data(t);
        using var c = Started(t, new FakeCdn(), saved: true);
        File.SetAttributes(Path.Combine(data, "settings.json"), FileAttributes.ReadOnly);
        try
        {
            using (DeniedDelete(data))
            {
                Assert.Equal(PassText.ApiClientNotRemoved(WarcraftLogsClientStore.FileName), c.RemoveWarcraftLogsClient());
            }
            Assert.Equal(ApiClientState.NotDeleted, c.Current.WarcraftLogsClient);
        }
        finally
        {
            File.SetAttributes(Path.Combine(data, "settings.json"), FileAttributes.Normal);
        }
    }

    [Fact]
    public void A_client_saved_while_the_settings_still_say_the_last_one_is_removed_is_said_at_risk_until_they_are_written()
    {
        using var t = new TempInstall();
        var data = ArmoryWorkerTests.Data(t);
        var file = WarcraftLogsClientStore.PathIn(data);
        var settings = Path.Combine(data, "settings.json");
        using (var c = Started(t, new FakeCdn(), saved: true))
        {
            File.SetAttributes(file, FileAttributes.ReadOnly);
            Assert.Equal(PassText.WarcraftLogsState(ApiClientState.NotDeleted), c.RemoveWarcraftLogsClient());
            File.SetAttributes(file, FileAttributes.Normal);
            File.SetAttributes(settings, FileAttributes.ReadOnly);
            try
            {
                Assert.Equal(PassText.ApiClientNotKept, c.SetWarcraftLogsClient("another-client", "another-secret"));
                Assert.Equal(ApiClientState.Saved, c.Current.WarcraftLogsClient);
                Assert.True(Settings.Load(data).WarcraftLogsRemoved);          // what the next start would read
            }
            finally
            {
                File.SetAttributes(settings, FileAttributes.Normal);
            }
            c.SetPaused(true);                                             // the settings written again
            Assert.False(Settings.Load(data).WarcraftLogsRemoved);

            // With settings that can be written, the same replacement is no warning.
            File.SetAttributes(file, FileAttributes.ReadOnly);
            Assert.NotNull(c.RemoveWarcraftLogsClient());
            File.SetAttributes(file, FileAttributes.Normal);
            Assert.True(Settings.Load(data).WarcraftLogsRemoved);
            Assert.Null(c.SetWarcraftLogsClient("another-client", "another-secret"));
            Assert.False(Settings.Load(data).WarcraftLogsRemoved);
        }
        using (var c = Started(t, new FakeCdn(), restart: true))
        {
            Assert.Equal(ApiClientState.Saved, c.Current.WarcraftLogsClient);
            Assert.Equal(new WarcraftLogsClient("another-client", "another-secret"), WarcraftLogsClientStore.Load(data, out _));
        }
    }

    [Fact]
    public void A_marker_left_on_disk_by_a_warned_save_is_cleared_by_the_next_save_even_after_a_remove()
    {
        using var t = new TempInstall();
        var data = ArmoryWorkerTests.Data(t);
        var file = WarcraftLogsClientStore.PathIn(data);
        var settings = Path.Combine(data, "settings.json");
        using (var c = Started(t, new FakeCdn(), saved: true))
        {
            File.SetAttributes(file, FileAttributes.ReadOnly);
            Assert.NotNull(c.RemoveWarcraftLogsClient());
            File.SetAttributes(file, FileAttributes.Normal);
            File.SetAttributes(settings, FileAttributes.ReadOnly);
            try
            {
                Assert.Equal(PassText.ApiClientNotKept, c.SetWarcraftLogsClient("another-client", "another-secret"));
                Assert.Null(c.RemoveWarcraftLogsClient());                 // deleted this time
            }
            finally
            {
                File.SetAttributes(settings, FileAttributes.Normal);
            }
            // No write in between: the marker is still on disk, and this Save clears it.
            Assert.True(Settings.Load(data).WarcraftLogsRemoved);
            Assert.Null(c.SetWarcraftLogsClient("third-client", "third-secret"));
            Assert.False(Settings.Load(data).WarcraftLogsRemoved);
        }
        using (var c = Started(t, new FakeCdn(), restart: true))
        {
            Assert.Equal(ApiClientState.Saved, c.Current.WarcraftLogsClient);
            Assert.Equal(new WarcraftLogsClient("third-client", "third-secret"), WarcraftLogsClientStore.Load(data, out _));
        }
    }

    // The client's file cannot be deleted, and File.Exists says it is not there (measured 2026-12-09).
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static IDisposable DeniedDelete(string data)
    {
        var file = Acl.Deny(WarcraftLogsClientStore.PathIn(data), FileSystemRights.Delete | FileSystemRights.ReadAttributes | FileSystemRights.ReadData);
        var dir = Acl.Deny(data, FileSystemRights.ListDirectory | FileSystemRights.ReadAttributes | FileSystemRights.DeleteSubdirectoriesAndFiles);
        return new Both(dir, file);
    }

    private sealed class Both(IDisposable first, IDisposable second) : IDisposable
    {
        public void Dispose()
        {
            first.Dispose();
            second.Dispose();
        }
    }

    [Fact]
    public void A_saved_client_this_user_cannot_read_is_said()
    {
        using var t = new TempInstall();
        Directory.CreateDirectory(ArmoryWorkerTests.Data(t));
        File.WriteAllBytes(WarcraftLogsClientStore.PathIn(ArmoryWorkerTests.Data(t)), [9, 9, 9, 9]);
        using var c = Started(t, new FakeCdn());
        Assert.Equal(ApiClientState.Unreadable, c.Current.WarcraftLogsClient);
        Assert.Contains("cannot be read", File.ReadAllText(c.LogPath));
    }
}
