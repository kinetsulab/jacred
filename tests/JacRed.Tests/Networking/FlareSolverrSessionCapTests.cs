using System.Collections;
using System.Net;
using System.Reflection;
using System.Text;
using JacRed.Infrastructure.Networking;
using JacRed.Models.AppConf;
using Newtonsoft.Json.Linq;
using Xunit;

namespace JacRed.Tests.Networking;

[CollectionDefinition("FlareSolverr", DisableParallelization = true)]
public class FlareSolverrCollection
{
}

[Collection("FlareSolverr")]
public class FlareSolverrSessionCapTests : IDisposable
{
    static readonly TimeSpan TestLimit = TimeSpan.FromSeconds(20);

    readonly FakeFlareSolverr _solver = new();
    readonly FlareSolverrSettings _previousSolver = AppInit.conf.flaresolverr;
    readonly CfFetchSettings _previousFetch = AppInit.conf.cffetch;

    public FlareSolverrSessionCapTests()
    {
        ClearanceProbe.Reset();
        ClearanceProbe.SetTiming("IdleTick", TimeSpan.FromHours(1));
        ClearanceProbe.SetTiming("SlotWait", TimeSpan.FromSeconds(5));
        ClearanceProbe.SetTiming("DestroyTimeout", TimeSpan.FromSeconds(60));
        AppInit.conf.cffetch = new CfFetchSettings { enable = false };
        UseSolver(maxSessions: 1);
    }

    public void Dispose()
    {
        ClearanceProbe.Reset();
        AppInit.conf.flaresolverr = _previousSolver;
        AppInit.conf.cffetch = _previousFetch;
        _solver.Dispose();
    }

    void UseSolver(int? maxSessions, int idleMinutes = 5, string crawlUrl = "")
    {
        var settings = new FlareSolverrSettings
        {
            enable = true,
            url = _solver.Url,
            crawlUrl = crawlUrl,
            maxTimeoutMs = 5000,
            sessionIdleMinutes = idleMinutes,
            browserTimeoutRetries = 0,
            recycleAfterTimeouts = 3
        };
        if (maxSessions is int limit)
            typeof(FlareSolverrSettings).GetProperty("maxSessions")?.SetValue(settings, limit);
        AppInit.conf.flaresolverr = settings;
    }

    static Task<string> Fetch(string host) => CloudflareClearance.FetchAsync($"https://{host}/page").WaitAsync(TestLimit);

    static string Name(string host) => CloudflareClearance.SessionNameFor(host);

    [Fact]
    public async Task ParallelHosts_NeverExceedDefaultCap()
    {
        UseSolver(maxSessions: null);
        _solver.PageDelay = TimeSpan.FromMilliseconds(150);

        var pages = await Task.WhenAll(Fetch("cap-a.test"), Fetch("cap-b.test"), Fetch("cap-c.test"), Fetch("cap-d.test"));

        Assert.All(pages, p => Assert.Equal(FakeFlareSolverr.Page, p));
        Assert.Equal(1, _solver.PeakBrowsers);
    }

    [Fact]
    public async Task CapOfTwo_AllowsTwoBrowsersAtOnce()
    {
        UseSolver(maxSessions: 2);
        _solver.PageDelay = TimeSpan.FromMilliseconds(150);

        var pages = await Task.WhenAll(Fetch("two-a.test"), Fetch("two-b.test"), Fetch("two-c.test"), Fetch("two-d.test"));

        Assert.All(pages, p => Assert.Equal(FakeFlareSolverr.Page, p));
        Assert.Equal(2, _solver.PeakBrowsers);
    }

    [Fact]
    public async Task SameHost_ReusesItsOwnSession()
    {
        for (int i = 0; i < 4; i++)
            Assert.Equal(FakeFlareSolverr.Page, await Fetch("same.test"));

        Assert.Equal(1, _solver.Count("sessions.create"));
        Assert.Equal(0, _solver.Count("sessions.destroy"));
    }

    [Fact]
    public async Task FullCap_ClosesLeastRecentlyUsedIdleSession()
    {
        UseSolver(maxSessions: 2);
        await Fetch("lru-a.test");
        await Fetch("lru-b.test");
        await Fetch("lru-a.test");

        Assert.Equal(FakeFlareSolverr.Page, await Fetch("lru-c.test"));

        Assert.Equal(new[] { Name("lru-a.test"), Name("lru-c.test") }, _solver.Browsers);
        Assert.Equal(new[] { Name("lru-b.test") }, _solver.Sessions("sessions.destroy"));
    }

    [Fact]
    public async Task BusySession_IsNotEvicted_WaiterGetsNullInBoundedTime()
    {
        ClearanceProbe.SetTiming("SlotWait", TimeSpan.FromMilliseconds(400));
        var release = _solver.HoldPages("busy-a.test");
        var busy = Fetch("busy-a.test");
        await _solver.Waiting("busy-a.test");

        string other = await Fetch("busy-b.test");

        Assert.Null(other);
        Assert.Equal(new[] { Name("busy-a.test") }, _solver.Browsers);
        Assert.Equal(0, _solver.Count("sessions.destroy"));

        release.SetResult();
        Assert.Equal(FakeFlareSolverr.Page, await busy);
    }

    [Fact]
    public async Task WaiterTakesSlot_WhenBusySessionFinishes()
    {
        var release = _solver.HoldPages("wait-a.test");
        var busy = Fetch("wait-a.test");
        await _solver.Waiting("wait-a.test");
        var waiter = Fetch("wait-b.test");
        await Task.Delay(300);
        Assert.Equal(new[] { Name("wait-a.test") }, _solver.Browsers);

        release.SetResult();

        Assert.Equal(FakeFlareSolverr.Page, await busy);
        Assert.Equal(FakeFlareSolverr.Page, await waiter);
        Assert.Equal(1, _solver.PeakBrowsers);
    }

    [Fact]
    public async Task QueuedPagesOfOneHost_ShareOneWait()
    {
        ClearanceProbe.SetTiming("SlotWait", TimeSpan.FromMilliseconds(800));
        var release = _solver.HoldPages("queue-a.test");
        var busy = Fetch("queue-a.test");
        await _solver.Waiting("queue-a.test");

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var pages = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Fetch("queue-b.test")));

        Assert.All(pages, Assert.Null);
        Assert.InRange(clock.ElapsedMilliseconds, 0, 2400);
        release.SetResult();
        await busy;
    }

    [Fact]
    public async Task NullAnswerTwice_SessionIsDestroyedBeforeNextCreate()
    {
        _solver.BreakPages("null.test", times: 2);
        Assert.Null(await Fetch("null.test"));
        int seen = _solver.Log.Count;

        Assert.Equal(FakeFlareSolverr.Page, await Fetch("null.test"));

        Assert.Equal(
            new[] { "sessions.destroy", "sessions.create", "request.get" },
            _solver.Log.Skip(seen).Select(c => c.Cmd));
    }

    [Fact]
    public async Task NullAnswerTwice_OtherHostClosesTheUnknownBrowser()
    {
        _solver.BreakPages("null-a.test", times: 2);
        Assert.Null(await Fetch("null-a.test"));
        Assert.Equal(new[] { Name("null-a.test") }, _solver.Browsers);

        Assert.Equal(FakeFlareSolverr.Page, await Fetch("null-b.test"));

        Assert.Equal(new[] { Name("null-b.test") }, _solver.Browsers);
        Assert.Equal(1, _solver.PeakBrowsers);
    }

    [Fact]
    public async Task FailedCreate_ThatLeftABrowser_IsClosedByIdleTimer()
    {
        _solver.BreakCreate("create.test", leaveBrowser: true);
        Assert.Null(await Fetch("create.test"));
        Assert.Equal(new[] { Name("create.test") }, _solver.Browsers);

        ClearanceProbe.IdleTick();

        Assert.Empty(_solver.Browsers);
    }

    [Fact]
    public async Task NullAnswer_IsClosedByIdleTimer_WithoutIdleMinutes()
    {
        UseSolver(maxSessions: 1, idleMinutes: 0);
        _solver.BreakPages("timer.test", times: 2);
        Assert.Null(await Fetch("timer.test"));

        ClearanceProbe.IdleTick();

        Assert.Empty(_solver.Browsers);
    }

    [Fact]
    public async Task CreateFinishedAfterClientTimeout_IsClosedByLaterTick()
    {
        AppInit.conf.flaresolverr.maxTimeoutMs = -29600;
        _solver.DelayCreate("late.test", TimeSpan.FromMilliseconds(1200));
        Assert.Null(await Fetch("late.test"));
        Assert.Empty(_solver.Browsers);

        ClearanceProbe.IdleTick();
        await _solver.BrowserUp(Name("late.test"));
        ClearanceProbe.IdleTick();

        Assert.Empty(_solver.Browsers);
    }

    [Fact]
    public async Task IdleSession_IsClosedAfterIdleMinutes_FreshOneStays()
    {
        UseSolver(maxSessions: 0);
        await Fetch("old.test");
        await Fetch("new.test");
        ClearanceProbe.Age(Name("old.test"), TimeSpan.FromMinutes(6));

        ClearanceProbe.IdleTick();

        Assert.Equal(new[] { Name("new.test") }, _solver.Browsers);
    }

    [Fact]
    public async Task FailedIdleDestroy_IsRetriedOnNextTick()
    {
        await Fetch("retry.test");
        ClearanceProbe.Age(Name("retry.test"), TimeSpan.FromMinutes(6));
        _solver.BreakDestroy(times: 1);

        ClearanceProbe.IdleTick();
        Assert.Equal(new[] { Name("retry.test") }, _solver.Browsers);
        ClearanceProbe.IdleTick();

        Assert.Empty(_solver.Browsers);
    }

    [Fact]
    public async Task DestroyThatAlwaysFails_IsGivenUpAfterThreeTicks()
    {
        await Fetch("stuck.test");
        ClearanceProbe.Age(Name("stuck.test"), TimeSpan.FromMinutes(6));
        _solver.BreakDestroy(times: 100);

        for (int i = 0; i < 6; i++)
            ClearanceProbe.IdleTick();

        Assert.Equal(3, _solver.Count("sessions.destroy"));
        Assert.Equal(FakeFlareSolverr.Page, await Fetch("other.test"));
    }

    [Fact]
    public async Task FailedRecycleDestroy_KeepsTheSessionTracked()
    {
        await Fetch("recycle.test");
        _solver.BreakDestroy(times: 1);
        _solver.BreakCreate("recycle.test", leaveBrowser: false);

        await CloudflareClearance.RecycleSession("recycle.test").WaitAsync(TestLimit);
        Assert.Equal(new[] { Name("recycle.test") }, _solver.Browsers);
        ClearanceProbe.IdleTick();

        Assert.Empty(_solver.Browsers);
    }

    [Fact]
    public async Task FailedEviction_ReturnsNull_AndDoesNotOpenASecondBrowser()
    {
        await Fetch("evict-a.test");
        _solver.BreakDestroy(times: 1);

        Assert.Null(await Fetch("evict-b.test"));
        Assert.Equal(new[] { Name("evict-a.test") }, _solver.Browsers);
        ClearanceProbe.IdleTick();

        Assert.Equal(FakeFlareSolverr.Page, await Fetch("evict-b.test"));
        Assert.Equal(1, _solver.PeakBrowsers);
    }

    [Fact]
    public async Task HungDestroy_IsBounded()
    {
        ClearanceProbe.SetTiming("DestroyTimeout", TimeSpan.FromMilliseconds(400));
        await Fetch("hung-a.test");
        _solver.DestroyDelay = TimeSpan.FromSeconds(3);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await Fetch("hung-b.test"));

        Assert.InRange(clock.ElapsedMilliseconds, 0, 2500);
    }

    [Fact]
    public async Task ManyHostsAndPages_FinishWithoutDeadlock_UnderCap()
    {
        ClearanceProbe.SetTiming("SlotWait", TimeSpan.FromSeconds(15));
        _solver.PageDelay = TimeSpan.FromMilliseconds(5);
        var hosts = new[] { "dl-a.test", "dl-b.test", "dl-c.test", "dl-d.test" };
        using var stop = new CancellationTokenSource();
        var ticks = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                ClearanceProbe.IdleTick();
                await Task.Delay(5);
            }
        });

        var work = hosts
            .SelectMany(h => Enumerable.Range(0, 8).Select(_ => Fetch(h)))
            .Cast<Task>()
            .Concat(hosts.Select(h => CloudflareClearance.RecycleSession(h)))
            .ToArray();
        await Task.WhenAll(work).WaitAsync(TestLimit);
        stop.Cancel();
        await ticks;

        Assert.Equal(1, _solver.PeakBrowsers);
        Assert.All(work.OfType<Task<string>>(), t => Assert.Equal(FakeFlareSolverr.Page, t.Result));
    }

    [Fact]
    public async Task Unlimited_OpensOneBrowserPerHost_AsBefore()
    {
        UseSolver(maxSessions: 0);
        _solver.PageDelay = TimeSpan.FromMilliseconds(150);

        await Task.WhenAll(Fetch("free-a.test"), Fetch("free-b.test"), Fetch("free-c.test"));

        Assert.Equal(3, _solver.Browsers.Length);
        Assert.Equal(3, _solver.Count("sessions.create"));
        Assert.Equal(0, _solver.Count("sessions.destroy"));
    }

    [Fact]
    public async Task CapIsPerSolver_CrawlSolverHasItsOwn()
    {
        using var crawl = new FakeFlareSolverr();
        UseSolver(maxSessions: 1, crawlUrl: crawl.Url);

        await Fetch("main.test");
        using (CloudflareClearance.UseCrawlLane())
            await Fetch("crawl.test");

        Assert.Equal(new[] { Name("main.test") }, _solver.Browsers);
        Assert.Equal(new[] { Name("crawl.test") }, crawl.Browsers);
    }

    [Fact]
    public async Task Startup_DestroysOnlyLeftoversWithOurPrefix()
    {
        using var crawl = new FakeFlareSolverr();
        UseSolver(maxSessions: 1, crawlUrl: crawl.Url);
        _solver.Seed("jacred-rutracker_org", "jacred", "someone-else", "jacredother");
        crawl.Seed("jacred-nnmclub_to");

        await ClearanceProbe.Cleanup();

        Assert.Equal(new[] { "jacredother", "someone-else" }, _solver.Browsers);
        Assert.Empty(crawl.Browsers);
    }

    [Fact]
    public async Task Startup_LeavesSessionsOfThisProcessAlone()
    {
        await Fetch("mine.test");
        _solver.Seed("jacred-leftover_test");

        await ClearanceProbe.Cleanup();

        Assert.Equal(new[] { Name("mine.test") }, _solver.Browsers);
        Assert.Equal(FakeFlareSolverr.Page, await Fetch("mine.test"));
    }

    [Fact]
    public async Task Startup_FailedDestroyIsRetriedByTimer()
    {
        _solver.Seed("jacred-leftover_test");
        _solver.BreakDestroy(times: 1);

        await ClearanceProbe.Cleanup();
        Assert.Single(_solver.Browsers);
        ClearanceProbe.IdleTick();

        Assert.Empty(_solver.Browsers);
    }

    [Fact]
    public async Task IdleTimer_StillTicks_WhileAnotherHostStaysBusy()
    {
        UseSolver(maxSessions: 0);
        var tick = ClearanceProbe.SetTiming("IdleTick", TimeSpan.FromMilliseconds(400))
            ? TimeSpan.FromMilliseconds(400)
            : TimeSpan.FromMinutes(1);
        await Fetch("starved.test");
        ClearanceProbe.Age(Name("starved.test"), TimeSpan.FromMinutes(6));

        var until = DateTime.UtcNow + tick * 2;
        while (DateTime.UtcNow < until)
        {
            await Fetch("chatty.test");
            await Task.Delay(tick / 6);
        }

        Assert.Equal(new[] { Name("chatty.test") }, _solver.Browsers);
    }

    static class ClearanceProbe
    {
        const BindingFlags Hidden = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        static readonly Type Target = typeof(CloudflareClearance);

        static IDictionary Sessions => (IDictionary)Target.GetField("_sessions", Hidden)!.GetValue(null)!;

        public static void Reset()
        {
            var timer = Target.GetField("_idleTimer", Hidden)!;
            ((IDisposable)timer.GetValue(null))?.Dispose();
            timer.SetValue(null, null);
            Sessions.Clear();
        }

        public static bool SetTiming(string field, TimeSpan value)
        {
            var f = Target.GetField(field, Hidden);
            f?.SetValue(null, value);
            return f != null;
        }

        public static void IdleTick()
        {
            var result = Target.GetMethod("CloseIfIdle", Hidden)!.Invoke(null, null);
            (result as Task)?.WaitAsync(TestLimit).GetAwaiter().GetResult();
        }

        public static void Age(string sessionName, TimeSpan by)
        {
            foreach (var session in Sessions.Values)
            {
                var type = session.GetType();
                if ((string)type.GetField("Name", Hidden)!.GetValue(session) == sessionName)
                    type.GetField("LastUse", Hidden)!.SetValue(session, DateTime.UtcNow - by);
            }
        }

        public static async Task Cleanup()
        {
            var method = Target.GetMethod("CloseLeftoversAsync", Hidden);
            if (method != null)
                await ((Task)method.Invoke(null, new object[] { CancellationToken.None })!).WaitAsync(TestLimit);
        }
    }

    sealed class FakeFlareSolverr : IDisposable
    {
        public const string Page = "<html>page</html>";

        readonly HttpListener _listener = new();
        readonly object _lock = new();
        readonly SortedSet<string> _browsers = new(StringComparer.Ordinal);
        readonly List<(string Cmd, string Session)> _log = new();
        readonly Dictionary<string, int> _brokenPages = new();
        readonly Dictionary<string, bool> _brokenCreate = new();
        readonly Dictionary<string, TimeSpan> _slowCreate = new();
        readonly Dictionary<string, TaskCompletionSource> _held = new();
        readonly Dictionary<string, TaskCompletionSource> _waiting = new();
        int _brokenDestroy;

        public string Url { get; }
        public TimeSpan PageDelay { get; set; }
        public TimeSpan DestroyDelay { get; set; }
        public int PeakBrowsers { get; private set; }

        public FakeFlareSolverr()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public string[] Browsers { get { lock (_lock) return _browsers.ToArray(); } }
        public List<(string Cmd, string Session)> Log { get { lock (_lock) return _log.ToList(); } }
        public int Count(string cmd) => Log.Count(c => c.Cmd == cmd);
        public string[] Sessions(string cmd) => Log.Where(c => c.Cmd == cmd).Select(c => c.Session).ToArray();
        public void Seed(params string[] names) { lock (_lock) foreach (var n in names) _browsers.Add(n); }
        public void BreakPages(string host, int times) { lock (_lock) _brokenPages[Name(host)] = times; }
        public void BreakCreate(string host, bool leaveBrowser) { lock (_lock) _brokenCreate[Name(host)] = leaveBrowser; }
        public void DelayCreate(string host, TimeSpan delay) { lock (_lock) _slowCreate[Name(host)] = delay; }
        public void BreakDestroy(int times) { lock (_lock) _brokenDestroy = times; }

        public TaskCompletionSource HoldPages(string host)
        {
            lock (_lock)
            {
                _waiting[Name(host)] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return _held[Name(host)] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public Task Waiting(string host)
        {
            lock (_lock)
                return _waiting[Name(host)].Task.WaitAsync(TestLimit);
        }

        public async Task BrowserUp(string name)
        {
            var until = DateTime.UtcNow + TestLimit;
            while (!Browsers.Contains(name) && DateTime.UtcNow < until)
                await Task.Delay(20);
            Assert.Contains(name, Browsers);
        }

        async Task AcceptAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch { return; }
                _ = Task.Run(() => AnswerAsync(context));
            }
        }

        async Task AnswerAsync(HttpListenerContext context)
        {
            try
            {
                using var reader = new StreamReader(context.Request.InputStream);
                var body = JObject.Parse(await reader.ReadToEndAsync());
                string cmd = body.Value<string>("cmd");
                string session = body.Value<string>("session");
                lock (_lock)
                    _log.Add((cmd, session));

                var answer = cmd switch
                {
                    "sessions.create" => await CreateAsync(session),
                    "sessions.destroy" => await DestroyAsync(session),
                    "sessions.list" => new JObject { ["status"] = "ok", ["sessions"] = new JArray(Browsers) },
                    _ => await GetAsync(session)
                };
                await WriteAsync(context, answer?.ToString() ?? "");
            }
            catch
            {
                context.Response.Abort();
            }
        }

        async Task<JObject> CreateAsync(string session)
        {
            TimeSpan delay;
            lock (_lock)
                _slowCreate.TryGetValue(session, out delay);
            await Task.Delay(delay);

            lock (_lock)
            {
                if (_brokenCreate.Remove(session, out bool leave))
                {
                    if (leave)
                        Open(session);
                    return Error("Message: Can not connect to the Service chromedriver");
                }
                Open(session);
            }
            return new JObject { ["status"] = "ok", ["message"] = "Session created successfully.", ["session"] = session };
        }

        async Task<JObject> DestroyAsync(string session)
        {
            await Task.Delay(DestroyDelay);
            lock (_lock)
            {
                if (_brokenDestroy > 0)
                {
                    _brokenDestroy--;
                    return null;
                }
                return _browsers.Remove(session)
                    ? new JObject { ["status"] = "ok", ["message"] = "The session has been removed." }
                    : Error("The session doesn't exist.");
            }
        }

        async Task<JObject> GetAsync(string session)
        {
            TaskCompletionSource held;
            lock (_lock)
            {
                Open(session);
                if (_brokenPages.TryGetValue(session, out int left) && left > 0)
                {
                    _brokenPages[session] = left - 1;
                    return null;
                }
                _held.TryGetValue(session, out held);
                if (held != null)
                    _waiting[session].TrySetResult();
            }
            if (held != null)
                await held.Task;
            await Task.Delay(PageDelay);
            return new JObject
            {
                ["status"] = "ok",
                ["solution"] = new JObject { ["status"] = 200, ["response"] = Page, ["cookies"] = new JArray() }
            };
        }

        void Open(string session)
        {
            _browsers.Add(session);
            PeakBrowsers = Math.Max(PeakBrowsers, _browsers.Count);
        }

        static JObject Error(string message) => new() { ["status"] = "error", ["message"] = "Error: " + message };

        static async Task WriteAsync(HttpListenerContext context, string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            context.Response.ContentType = "application/json";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes);
            context.Response.Close();
        }

        public void Dispose()
        {
            lock (_lock)
                foreach (var h in _held.Values)
                    h.TrySetResult();
            _listener.Close();
        }
    }
}
