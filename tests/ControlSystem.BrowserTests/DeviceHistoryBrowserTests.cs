using System.Runtime.CompilerServices;
using System.Text.Json;
using ControlSystem.Contracts;
using ControlSystem.Server.Monitoring;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace ControlSystem.BrowserTests;

public sealed class DeviceHistoryBrowserTests
{
    [Fact]
    public async Task Anonymous_device_route_redirects_without_reading_history()
    {
        var history = new HistoryReader();
        await using var host = await BrowserHost.StartAsync(historyReader: history);
        await host.PublishAsync("private-history-device");
        await using var context = await host.CreateContextAsync();
        var page = await host.NewPageAsync(context);
        await page.GotoAsync($"/devices/{host.DeviceId}");
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Вход оператора" })).ToBeVisibleAsync();
        Assert.Equal(0, history.Reads);
        Assert.Equal(0, host.Store.Reads);
        Assert.DoesNotContain("private-history-device", await page.ContentAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_charts_ranges_disks_mobile_and_session_cleanup_work_with_trusted_TLS(bool expiry)
    {
        var history = new HistoryReader();
        await using var host = await BrowserHost.StartAsync(historyReader: history);
        await host.PublishAsync("history-browser-device");
        await using var context = await host.CreateContextAsync();
        var page = await host.NewPageAsync(context);
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        await host.LoginAsync(page);
        await page.GetByRole(AriaRole.Link, new() { Name = "history-browser-device", Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "history-browser-device", Exact = true })).ToBeVisibleAsync();
        await Expect(page.Locator("canvas")).ToHaveCountAsync(3);
        await page.WaitForFunctionAsync("typeof Chart !== 'undefined' && Object.keys(Chart.instances).length === 3");
        await page.GetByRole(AriaRole.Button, new() { Name = "6h", Exact = true }).ClickAsync();
        await Expect(page.GetByText("среднее за 60 секунд", new() { Exact = false })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "24h", Exact = true }).ClickAsync();
        await Expect(page.GetByText("среднее за 300 секунд", new() { Exact = false })).ToBeVisibleAsync();
        await page.WaitForFunctionAsync("Object.values(Chart.instances).length === 3 && Object.values(Chart.instances).every(c => c.data.labels.length === 288)");
        await page.GetByLabel("Диск: свободное место", new() { Exact = true }).SelectOptionAsync("D:");
        await page.WaitForFunctionAsync("Object.values(Chart.instances).some(c => c.data.datasets[0].label.includes('D:') && c.data.datasets[0].data.some(v => v === 237))");
        await page.Locator("summary").First.ClickAsync();
        await Expect(page.Locator("details").First.Locator("table")).ToBeVisibleAsync();
        Assert.Contains("UTC", await page.Locator("details").First.InnerTextAsync());
        Assert.DoesNotContain(host.AgentToken, await page.ContentAsync());
        Assert.DoesNotContain(host.OperatorToken, await page.ContentAsync());
        if (!expiry) await page.ScreenshotAsync(new() { Path = "/private/tmp/controlsystem-device-history.png", FullPage = true });
        await page.SetViewportSizeAsync(390, 844);
        // Chart.js resizes via ResizeObserver/requestAnimationFrame; wait for its layout.
        try
        {
            await page.WaitForFunctionAsync("document.documentElement.scrollWidth <= innerWidth + 1", null, new() { Timeout = 5_000 });
        }
        catch (PlaywrightException error)
        {
            var overflow = await page.EvaluateAsync<string>("JSON.stringify([...document.querySelectorAll('body *')].filter(e => e.getBoundingClientRect().right > innerWidth + 1).map(e => ({tag:e.tagName,cls:e.className,width:e.getBoundingClientRect().width,right:e.getBoundingClientRect().right})).slice(0,20))");
            throw new InvalidOperationException("Mobile overflow: " + overflow, error);
        }
        await page.WaitForFunctionAsync("Object.values(Chart.instances).every(c => c.scales.x.ticks.length <= 3)");
        if (!expiry) await page.ScreenshotAsync(new() { Path = "/private/tmp/controlsystem-device-history-mobile.png", FullPage = true });
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth + 1"), "Mobile page must fit viewport; tables scroll inside their regions.");
        var select = page.GetByLabel("Диск: свободное место", new() { Exact = true });
        await select.FocusAsync();
        await Expect(select).ToBeFocusedAsync();
        await select.PressAsync("ArrowUp");
        await select.PressAsync("Enter");
        if (expiry) host.ExpireSession();
        else
        {
            var logout = await host.NewPageAsync(context);
            await logout.GotoAsync("/");
            await logout.GetByRole(AriaRole.Button, new() { Name = "Выйти", Exact = true }).ClickAsync();
            await Expect(logout.GetByRole(AriaRole.Heading, new() { Name = "Вход оператора" })).ToBeVisibleAsync();
        }
        await Expect(page.GetByText("Сессия завершена.", new() { Exact = false })).ToBeVisibleAsync(new() { Timeout = 10_000 });
        await Expect(page.Locator("canvas")).ToHaveCountAsync(0);
        await page.WaitForFunctionAsync("Object.keys(Chart.instances).length === 0");
        var reads = history.Reads;
        await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(reads, history.Reads);
        Assert.Empty(errors);
    }

    private static ProcessMonitoringTelemetry Sample(bool running) => new(ProcessCollectionStatus.Collected,
        [running ? new("show", "E2E player", ProcessObservationStatus.Running, 1, [new(1234, null, 4)], false)
                 : new("show", "E2E player", ProcessObservationStatus.Stopped, 0, [], false)]);

    [Fact]
    public async Task Application_status_and_transitions_refresh_without_losing_charts()
    {
        await using var host = await BrowserHost.StartAsync(historyReader: new HistoryReader());
        await host.PublishAsync("process-device", Sample(true));
        await using var context = await host.CreateContextAsync();
        var page = await host.NewPageAsync(context);
        await host.LoginAsync(page);
        await Expect(page.GetByText("Running 1 / 1")).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "process-device" }).ClickAsync();
        var panel = page.Locator(".process-panel");
        await Expect(panel.GetByText("E2E player", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(panel.GetByText("PID 1234 · 4")).ToBeVisibleAsync();
        await page.WaitForFunctionAsync("typeof Chart !== 'undefined' && Object.keys(Chart.instances).length === 3");
        await host.PublishAsync("process-device", Sample(false));
        await page.GetByRole(AriaRole.Button, new() { Name = "Обновить", Exact = true }).ClickAsync();
        await Expect(panel.GetByText("Stopped", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(panel.GetByText("PID 1234")).ToHaveCountAsync(0);
        await panel.GetByRole(AriaRole.Button, new() { Name = "Показать переходы за 24 часа" }).ClickAsync();
        await Expect(panel.GetByText("Running → Stopped")).ToBeVisibleAsync();
        await Expect(page.Locator("canvas")).ToHaveCountAsync(3);
        await page.WaitForFunctionAsync("Object.keys(Chart.instances).length === 3");
    }

    private sealed class HistoryReader : IDeviceHistoryReader
    {
        private int _reads;
        public int Reads => Volatile.Read(ref _reads);
        public bool IsAvailable => true;
        public async IAsyncEnumerable<DeviceHistoryRow> ReadAsync(Guid deviceId, DateTimeOffset startUtc,
            DateTimeOffset endUtc, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _reads);
            await Task.CompletedTask;
            for (var index = 60; index > 0; index--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var time = endUtc.AddSeconds(index == 1 ? -80 : -index * 45);
                var telemetry = new TelemetrySnapshot(20 + 15 * Math.Sin(index / 6d), 16L << 30,
                    (8L << 30) + index * 10_000_000L, 100,
                    [new("C:", 500L << 30, (100L << 30) + index * 10_000_000L), new("D:", 500L << 30, 237L << 30)], index <= 2 ? Sample(index == 2) : null);
                yield return new(61 - index, time, JsonSerializer.Serialize(telemetry, MonitoringProtocol.Json), true);
            }
        }
    }
}
