using System.Reflection;
using ControlSystem.Server.Components;
using Microsoft.JSInterop;

namespace ControlSystem.Tests;

public sealed class HistoryChartLifecycleTests
{
    [Fact]
    public async Task Pending_import_is_shared_and_late_proxy_is_released_once_without_rendering()
    {
        var js = new PendingJS();
        var module = new Module();
        var chart = new TestChart(js);
        var first = chart.RenderAsync();
        var second = chart.RenderAsync();
        Assert.Equal(1, js.Imports);
        await chart.DisposeAsync();
        js.Completion.SetResult(module);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, module.Disposals);
        Assert.Equal(0, module.Renders);
        Assert.Equal(0, module.ChartDisposals);
    }

    [Fact]
    public async Task Loaded_chart_and_proxy_are_released_once_even_after_repeated_disposal()
    {
        var js = new PendingJS();
        var module = new Module();
        js.Completion.SetResult(module);
        var chart = new TestChart(js);
        await chart.RenderAsync();
        Assert.Equal(1, module.Renders);
        await chart.DisposeAsync();
        await chart.DisposeAsync();
        Assert.Equal(1, module.ChartDisposals);
        Assert.Equal(1, module.Disposals);
    }

    private sealed class TestChart : HistoryChart
    {
        public TestChart(IJSRuntime js)
        {
            typeof(HistoryChart).GetProperty("JS", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(this, js);
            CanPublish = () => Task.FromResult(true);
        }
        public Task RenderAsync() => base.OnAfterRenderAsync(false);
    }

    private sealed class PendingJS : IJSRuntime
    {
        public int Imports { get; private set; }
        public TaskCompletionSource<IJSObjectReference> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, CancellationToken.None, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Assert.Equal("import", identifier);
            Imports++;
            return new(ConvertAsync<T>());
        }
        private async Task<T> ConvertAsync<T>() => (T)(object)await Completion.Task;
    }
    private sealed class Module : IJSObjectReference
    {
        public int Renders { get; private set; }
        public int ChartDisposals { get; private set; }
        public int Disposals { get; private set; }
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, CancellationToken.None, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "render") Renders++;
            else if (identifier == "dispose") ChartDisposals++;
            else throw new InvalidOperationException(identifier);
            return ValueTask.FromResult(default(T)!);
        }
        public ValueTask DisposeAsync() { Disposals++; return ValueTask.CompletedTask; }
    }
}
