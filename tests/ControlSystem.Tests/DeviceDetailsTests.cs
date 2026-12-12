using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using ControlSystem.Contracts;
using ControlSystem.Server.Components.Pages;
using ControlSystem.Server.Monitoring;
using ControlSystem.Server.Security;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace ControlSystem.Tests;

public sealed class DeviceDetailsTests
{
    [Fact]
    public async Task Authorized_device_renders_snapshot_offline_charts_and_accessible_UTC_tables()
    {
        await using var h = await Harness.CreateAsync();
        h.Clock.Now = h.Clock.Now.AddSeconds(36);
        await h.StartAsync();
        var html = await h.HtmlAsync();
        Assert.Contains("EXHIBIT-01", html);
        Assert.Contains("Offline", html);
        Assert.Contains("NotReported", html);
        Assert.Contains("метрики могут быть устаревшими", html);
        Assert.Contains("Симулятор", html);
        Assert.Contains("UTC", html);
        Assert.Contains("Период истории", html);
        Assert.Contains("aria-pressed=\"true\"", html);
        Assert.Contains("RAM: занято", html);
        Assert.Contains("GiB", html);
        Assert.Equal(3, html.Split("<canvas").Length - 1);
        Assert.Equal(3, html.Split("<caption>").Length - 1);
        Assert.Contains("Нет данных", html);
        Assert.Contains("history-disk", html);
        Assert.Equal(1, h.Reader.Reads);
    }

    [Theory]
    [InlineData("anonymous")]
    [InlineData("revoked")]
    [InlineData("expired")]
    public async Task Invalid_session_before_read_never_reads_history(string mode)
    {
        await using var h = await Harness.CreateAsync();
        if (mode == "anonymous") h.Authentication.SetAnonymous();
        if (mode == "revoked") h.Sessions.Revoke(h.Principal);
        if (mode == "expired") h.Clock.Now = h.Clock.Now.AddHours(2);
        await h.StartAsync();
        var html = await h.HtmlAsync();
        Assert.Contains("Сессия завершена", html);
        Assert.DoesNotContain("EXHIBIT-01", html);
        Assert.Equal(0, h.Reader.Reads);
    }

    [Fact]
    public async Task Unknown_device_does_not_read_history()
    {
        await using var h = await Harness.CreateAsync();
        await h.StartAsync(deviceId: Guid.NewGuid());
        Assert.Contains("Устройство не найдено", await h.HtmlAsync());
        Assert.Equal(0, h.Reader.Reads);
    }

    [Theory]
    [InlineData("empty", "Нет данных за выбранный период")]
    [InlineData("unavailable", "В режиме InMemory история не сохраняется")]
    [InlineData("limit", "Превышен лимит чтения истории")]
    [InlineData("error", "Не удалось загрузить историю")]
    public async Task Honest_history_states_do_not_render_partial_charts(string mode, string expected)
    {
        await using var h = await Harness.CreateAsync();
        h.Reader.IsAvailable = mode != "unavailable";
        h.Reader.Acquire = (_, end, _) => mode switch
        {
            "empty" => Task.FromResult<IReadOnlyList<DeviceHistoryRow>>([]),
            "limit" => Task.FromResult<IReadOnlyList<DeviceHistoryRow>>([new(1, end.AddMinutes(-1), "")]),
            "error" => throw new InvalidOperationException("private error details"),
            _ => Task.FromResult<IReadOnlyList<DeviceHistoryRow>>([Row(end.AddMinutes(-1), 25)])
        };
        await h.StartAsync();
        var html = await h.HtmlAsync();
        Assert.Contains(expected, html);
        Assert.DoesNotContain("<canvas", html);
        Assert.DoesNotContain("private error details", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logout_or_expiry_during_awaited_history_does_not_publish_snapshot_or_series(bool expiry)
    {
        await using var h = await Harness.CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<IReadOnlyList<DeviceHistoryRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Reader.Acquire = (_, _, _) => { entered.TrySetResult(); return complete.Task; };
        await h.StartAsync(wait: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Contains("Загрузка истории", await h.HtmlAsync());
        var originalSample = h.Clock.Now.AddMinutes(-1);
        if (expiry) h.Clock.Now = h.Clock.Now.AddHours(2);
        else h.Sessions.Revoke(h.Principal);
        complete.SetResult([Row(originalSample, 91)]);
        await h.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var html = await h.HtmlAsync();
        Assert.Contains("Сессия завершена", html);
        Assert.DoesNotContain("EXHIBIT-01", html);
        Assert.DoesNotContain("<canvas", html);
    }

    [Fact]
    public async Task Authentication_notification_cancels_inflight_read_and_clears_UI()
    {
        await using var h = await Harness.CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Reader.Acquire = async (_, _, token) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            catch (OperationCanceledException) { canceled.TrySetResult(); throw; }
            return [];
        };
        await h.StartAsync(wait: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await h.DispatchAsync(() => { h.Sessions.Revoke(h.Principal); h.Authentication.SetAnonymous(); return Task.CompletedTask; });
        await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await h.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.DoesNotContain("<canvas", await h.HtmlAsync());
        Assert.Contains("Сессия завершена", await h.HtmlAsync());
    }

    [Fact]
    public async Task Range_change_cancels_old_request_and_never_publishes_its_late_result()
    {
        await using var h = await Harness.CreateAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<IReadOnlyList<DeviceHistoryRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Reader.Acquire = (_, end, _) =>
        {
            if (++calls == 1) { entered.TrySetResult(); return complete.Task; }
            return Task.FromResult<IReadOnlyList<DeviceHistoryRow>>([Row(end.AddMinutes(-1), 25)]);
        };
        await h.StartAsync(wait: false);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await h.DispatchAsync(() => h.Component!.RangeAsync(DeviceHistoryRange.SixHours));
        complete.SetResult([Row(h.Clock.Now.AddMinutes(-1), 91)]);
        await h.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var html = await h.HtmlAsync();
        Assert.Contains("среднее за 60 секунд", html);
        Assert.Contains(25d.ToString("F2"), html);
        Assert.DoesNotContain(91d.ToString("F2"), html);
        Assert.Equal(2, h.Reader.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disk_change_with_stale_principal_does_not_publish_after_revoke_or_expiry(bool expiry)
    {
        await using var h = await Harness.CreateAsync();
        h.Reader.Acquire = (_, end, _) => Task.FromResult<IReadOnlyList<DeviceHistoryRow>>([new(1, end.AddMinutes(-1),
            JsonSerializer.Serialize(new TelemetrySnapshot(25, 16L << 30, 8L << 30, 100,
                [new("C:", 500L << 30, 100L << 30), new("D:", 500L << 30, 237L << 30)]), MonitoringProtocol.Json))]);
        await h.StartAsync();
        Assert.DoesNotContain(237d.ToString("F2"), await h.HtmlAsync());
        if (expiry) h.Clock.Now = h.Clock.Now.AddHours(2);
        else h.Sessions.Revoke(h.Principal);
        await h.DispatchAsync(() => h.Component!.DiskAsync("D:"));
        var html = await h.HtmlAsync();
        Assert.DoesNotContain(237d.ToString("F2"), html);
        Assert.DoesNotContain("<canvas", html);
        Assert.Contains("Сессия завершена", html);
    }

    [Theory]
    [InlineData(ProcessCollectionStatus.Disabled, "Мониторинг процессов не настроен")]
    [InlineData(ProcessCollectionStatus.OmittedDueToSize, "OmittedDueToSize")]
    public async Task Absent_observations_are_never_shown_as_stopped(ProcessCollectionStatus status, string message)
    {
        await using var h = await Harness.CreateAsync(new(status, []));
        await h.StartAsync();
        var html = await h.HtmlAsync();
        Assert.Contains(message, html);
        Assert.DoesNotContain("Stopped", html);
    }

    [Fact]
    public async Task Offline_shows_last_process_observations_and_missing_metadata()
    {
        await using var h = await Harness.CreateAsync(new(ProcessCollectionStatus.Collected,
        [
            new("show", "Show player", ProcessObservationStatus.Running, 2, [new(98, null, 3)], true),
            new("aux", "Auxiliary", ProcessObservationStatus.Unknown, null, [], false)
        ]));
        h.Clock.Now = h.Clock.Now.AddSeconds(36);
        await h.StartAsync();
        var html = await h.HtmlAsync();
        Assert.Contains("Offline · последнее наблюдение", html);
        Assert.Contains("Show player", html);
        Assert.Contains("PID 98 · 3 · —", html);
        Assert.Contains("Показано только 1", html);
        Assert.Contains("Unknown", html);
        Assert.DoesNotContain("Stopped", html);
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("expiry")]
    [InlineData("switch")]
    public async Task Process_history_cannot_publish_after_session_or_device_change(string action)
    {
        await using var h = await Harness.CreateAsync();
        await h.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var complete = new TaskCompletionSource<IReadOnlyList<DeviceHistoryRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Reader.Acquire = (_, _, _) => { entered.TrySetResult(); return complete.Task; };
        var pending = h.DispatchAsync(() => h.Component!.LoadAsync());
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var end = h.Clock.Now;
        if (action == "logout") h.Sessions.Revoke(h.Principal);
        if (action == "expiry") h.Clock.Now = end.AddHours(2);
        if (action == "switch")
            await h.DispatchAsync(() => h.Component!.SetParametersAsync(ParameterView.FromDictionary(
                new Dictionary<string, object?> { ["DeviceId"] = Guid.NewGuid() })));

        DeviceHistoryRow Sample(int seconds, ProcessObservationStatus status) => new(seconds, end.AddSeconds(-seconds),
            JsonSerializer.Serialize(TestData.Heartbeat(end).Telemetry with
            {
                ProcessMonitoring = new(ProcessCollectionStatus.Collected,
                    [new("secret", "private-process", status, status == ProcessObservationStatus.Stopped ? 0 : null, [], false)])
            }, MonitoringProtocol.Json));
        complete.SetResult([Sample(20, ProcessObservationStatus.Stopped), Sample(10, ProcessObservationStatus.Unknown)]);
        await pending.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var html = await h.HtmlAsync();
        Assert.DoesNotContain("private-process", html);
        Assert.DoesNotContain("EXHIBIT-01", html);
        Assert.Contains(action == "switch" ? "Устройство не найдено" : "Сессия завершена", html);
    }

    private static DeviceHistoryRow Row(DateTimeOffset time, double cpu) => new(1, time,
        JsonSerializer.Serialize(new TelemetrySnapshot(cpu, 16L << 30, 8L << 30, 100, [new("C:\\", 500L << 30, 100L << 30)]), MonitoringProtocol.Json));

    public sealed class TestDetails : DeviceDetails
    {
        public async Task LoadAsync() { await LoadProcessesAsync(); StateHasChanged(); }
        public async Task RangeAsync(DeviceHistoryRange range) { await SetRangeAsync(range); StateHasChanged(); }
        public async Task DiskAsync(string disk) { await SetDiskAsync(disk); StateHasChanged(); }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class TestAuthentication(ClaimsPrincipal principal) : AuthenticationStateProvider
    {
        private AuthenticationState _state = new(principal);
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(_state);
        public void SetAnonymous() { _state = new(new ClaimsPrincipal(new ClaimsIdentity())); NotifyAuthenticationStateChanged(Task.FromResult(_state)); }
    }
    private sealed class Reader : IDeviceHistoryReader
    {
        public bool IsAvailable { get; set; } = true;
        public int Reads { get; private set; }
        public Func<DateTimeOffset, DateTimeOffset, CancellationToken, Task<IReadOnlyList<DeviceHistoryRow>>> Acquire { get; set; } =
            (_, end, _) => Task.FromResult<IReadOnlyList<DeviceHistoryRow>>([Row(end.AddMinutes(-1), 25)]);
        public async IAsyncEnumerable<DeviceHistoryRow> ReadAsync(Guid deviceId, DateTimeOffset startUtc, DateTimeOffset endUtc,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Reads++;
            var rows = await Acquire(startUtc, endUtc, cancellationToken);
            foreach (var row in rows) yield return row;
        }
    }
    private sealed class NoJS : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new InvalidOperationException("Static renderer must not run JS.");
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<T>(identifier, args);
    }
    private sealed class TestRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : StaticHtmlRenderer(services, loggerFactory)
    {
        public TestDetails? Component { get; private set; }
        protected override IComponent ResolveComponentForRenderMode(Type type, int? parentId, IComponentActivator activator, IComponentRenderMode mode)
        {
            var component = activator.CreateInstance(type);
            if (component is TestDetails details) Component = details;
            return component;
        }
    }
    private sealed class Harness(WebApplication app, AsyncServiceScope scope, TestRenderer renderer, Clock clock,
        Reader reader, OperatorCircuitSessions sessions, ClaimsPrincipal principal, TestAuthentication authentication) : IAsyncDisposable
    {
        public Clock Clock => clock;
        public Reader Reader => reader;
        public OperatorCircuitSessions Sessions => sessions;
        public ClaimsPrincipal Principal => principal;
        public TestAuthentication Authentication => authentication;
        public TestDetails? Component => renderer.Component;
        public Task Completion { get; private set; } = Task.CompletedTask;
        private Func<string> _html = () => "";
        public async Task StartAsync(bool wait = true, Guid? deviceId = null)
        {
            await renderer.Dispatcher.InvokeAsync(() =>
            {
                var root = renderer.BeginRenderingComponent(typeof(TestDetails), ParameterView.FromDictionary(new Dictionary<string, object?> { ["DeviceId"] = deviceId ?? TestData.DeviceId }));
                Completion = root.QuiescenceTask;
                _html = root.ToHtmlString;
            });
            if (wait) await Completion;
        }
        public Task<string> HtmlAsync() => renderer.Dispatcher.InvokeAsync(() => WebUtility.HtmlDecode(_html()));
        public Task DispatchAsync(Func<Task> action) => renderer.Dispatcher.InvokeAsync(action);
        public static async Task<Harness> CreateAsync(ProcessMonitoringTelemetry? processes = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Services.AddRazorComponents().AddInteractiveServerComponents();
            builder.Services.AddAuthorization(options => options.AddPolicy("OperatorUi", policy => policy.RequireRole("Operator")));
            builder.Services.AddCascadingAuthenticationState();
            var clock = new Clock();
            var reader = new Reader();
            var sessions = new OperatorCircuitSessions(clock);
            var principal = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim(ClaimTypes.Role, "Operator"),
                new Claim(OperatorCircuitSessions.SessionIdClaimType, sessions.Create(clock.Now.AddHours(1)))
            ], CookieAuthenticationDefaults.AuthenticationScheme));
            var authentication = new TestAuthentication(principal);
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddSingleton(sessions);
            builder.Services.AddSingleton<AuthenticationStateProvider>(authentication);
            builder.Services.AddSingleton<IJSRuntime, NoJS>();
            var store = new InMemoryDeviceStore();
            var heartbeat = TestData.Heartbeat(clock.Now);
            heartbeat = heartbeat with { Telemetry = heartbeat.Telemetry with { ProcessMonitoring = processes } };
            await store.UpsertAsync(DeviceSnapshot.From(heartbeat, clock.Now), CancellationToken.None);
            builder.Services.AddSingleton<IDeviceStore>(store);
            builder.Services.AddScoped<MonitoringService>();
            builder.Services.Configure<MonitoringOptions>(_ => { });
            builder.Services.AddSingleton<IDeviceHistoryReader>(reader);
            builder.Services.AddScoped<DeviceHistoryService>();
            builder.Services.AddScoped<ProcessHistoryService>();
            var app = builder.Build();
            var scope = app.Services.CreateAsyncScope();
            var renderer = new TestRenderer(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<ILoggerFactory>());
            return new(app, scope, renderer, clock, reader, sessions, principal, authentication);
        }
        public async ValueTask DisposeAsync() { await ((IAsyncDisposable)renderer).DisposeAsync(); await scope.DisposeAsync(); await app.DisposeAsync(); }
    }
}
