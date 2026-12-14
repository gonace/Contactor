using System.Net;
using Contactor.Web.Features.Discovery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Contactor.Tests.Web;

/// <summary>The page "Find devices on the network" (<c>/board/find</c>) as a browser first loads it.</summary>
public sealed class BoardFindPageTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    // Opened from a phone on a private network, the page would search that network at once; but the first answer is
    // prerendered, and the search waits for the live page. So the answer comes at once and nothing is asked.
    [Fact]
    public async Task Should_NotSearch_WhilePrerendered()
    {
        var logs = new SearchLog();
        await using var app = new TestWebApp(configureServices: services => services.AddSingleton<ILoggerProvider>(logs))
        {
            RemoteAddress = IPAddress.Parse("192.168.77.5"),
        };
        using var http = app.CreateClient();

        var html = WebUtility.HtmlDecode(await http.GetStringAsync("/board/find", Cancel));

        Assert.Contains("Find devices on the network", html, StringComparison.Ordinal);
        Assert.Empty(logs.Messages);
    }

    // What DeviceSearch logs: a search that started says so.
    private sealed class SearchLog : ILoggerProvider, ILogger
    {
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_messages)
                {
                    return [.. _messages];
                }
            }
        }

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(DeviceSearch).FullName ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_messages)
            {
                _messages.Add(formatter(state, exception));
            }
        }

        public void Dispose()
        {
        }
    }
}
