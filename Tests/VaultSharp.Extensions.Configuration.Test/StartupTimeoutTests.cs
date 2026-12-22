namespace VaultSharp.Extensions.Configuration.Test
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.IO;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Net.Sockets;
    using System.Threading;
    using System.Threading.Tasks;
    using FluentAssertions;
    using Microsoft.Extensions.Configuration;
    using Microsoft.Extensions.Logging;
    using VaultSharp.Core;
    using VaultSharp.V1.AuthMethods.AppRole;
    using Xunit;

    public class StartupTimeoutTests
    {
        [Fact]
        public void NoStartupTimeout_FailsOnTheFirstError()
        {
            using var vault = new StubVault(_ => HttpStatusCode.ServiceUnavailable);
            var logger = new RecordingLogger();
            var watch = Stopwatch.StartNew();

            var load = () => Build(vault.Address, TimeSpan.Zero, logger);

            load.Should().Throw<VaultApiException>().Which.HttpStatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
            logger.Warnings.Should().BeEmpty();
        }

        [Fact]
        public void StartupTimeout_RetriesASealedVaultUntilTheTimeout()
        {
            using var vault = new StubVault(_ => HttpStatusCode.ServiceUnavailable);
            var logger = new RecordingLogger();
            var watch = Stopwatch.StartNew();

            var load = () => Build(vault.Address, TimeSpan.FromSeconds(3.5), logger);

            load.Should().Throw<VaultApiException>().Which.HttpStatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            watch.Elapsed.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(3)); // waited 1 s, then 2 s
            vault.Requests.Should().Be(3);
            logger.Warnings.Should().HaveCount(2);
            logger.Warnings[0].Should().Contain("attempt 1").And.Contain("HTTP 503 (sealed or unavailable)").And.Contain("retrying in 1 s");
            logger.Warnings[1].Should().Contain("attempt 2").And.Contain("retrying in 2 s");
        }

        [Theory]
        [InlineData(HttpStatusCode.BadGateway)]
        [InlineData(HttpStatusCode.ServiceUnavailable)]
        [InlineData(HttpStatusCode.GatewayTimeout)]
        public void StartupTimeout_RetriesOnlyGatewayAndUnavailableStatuses(HttpStatusCode status)
        {
            // Fails once with the status, then answers.
            using var vault = new StubVault(request => request == 1 ? status : HttpStatusCode.NotFound);
            var logger = new RecordingLogger();

            var configuration = Build(vault.Address, TimeSpan.FromSeconds(30), logger);

            configuration.AsEnumerable().Should().BeEmpty();
            logger.Warnings.Should().ContainSingle().Which.Should().Contain($"HTTP {(int)status}");
        }

        [Theory]
        [InlineData(HttpStatusCode.BadRequest)]
        [InlineData(HttpStatusCode.Forbidden)]
        [InlineData((HttpStatusCode)429)]
        [InlineData(HttpStatusCode.InternalServerError)]
        [InlineData(HttpStatusCode.NotImplemented)]
        public void StartupTimeout_FailsAtOnceOnARefusal(HttpStatusCode refusal)
        {
            using var vault = new StubVault(_ => refusal);
            var logger = new RecordingLogger();
            var watch = Stopwatch.StartNew();

            var load = () => Build(vault.Address, TimeSpan.FromSeconds(30), logger);

            load.Should().Throw<VaultApiException>().Which.HttpStatusCode.Should().Be(refusal);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
            vault.Requests.Should().Be(1);
            logger.Warnings.Should().BeEmpty();
        }

        [Fact]
        public void StartupTimeout_LoadsAMissingPathAsEmptyConfiguration()
        {
            using var vault = new StubVault(_ => HttpStatusCode.NotFound);
            var logger = new RecordingLogger();

            var configuration = Build(vault.Address, TimeSpan.FromSeconds(30), logger);

            configuration.AsEnumerable().Should().BeEmpty();
            logger.Warnings.Should().BeEmpty();
        }

        [Fact]
        public void StartupTimeout_FailsAtOnceOnALoginNotFound()
        {
            // Only a 404 from the KV listing or read means a missing path or key; a 404 from login is an error.
            using var vault = new StubVault((_, path) => HttpStatusCode.NotFound);
            var logger = new RecordingLogger();
            var watch = Stopwatch.StartNew();

            var load = () => Build(vault.Address, TimeSpan.FromSeconds(30), logger, "missing-role", "secret");

            load.Should().Throw<VaultApiException>().Which.HttpStatusCode.Should().Be(HttpStatusCode.NotFound);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
            vault.Logins.Should().Be(1);
            logger.Warnings.Should().BeEmpty();
        }

        [Fact]
        public void StartupTimeout_BoundsTheWholeFirstLoad_ASlowRequestIncluded()
        {
            // Vault takes 3 s to answer, the budget is 250 ms.
            using var vault = new StubVault((_, _) => HttpStatusCode.NotFound, delay: _ => TimeSpan.FromSeconds(3));
            var logger = new RecordingLogger();
            var watch = Stopwatch.StartNew();

            var load = () => Build(vault.Address, TimeSpan.FromMilliseconds(250), logger);

            load.Should().Throw<TimeoutException>().WithMessage("*startup timeout of 0.25 s*");
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1.5));
            vault.Requests.Should().Be(1);
            logger.Warnings.Should().BeEmpty();
        }

        [Fact]
        public void StartupTimeout_CutsShortARetryThatWouldOutlastTheBudget()
        {
            // 503 at once, then a 3 s answer: the retry after 1 s gets only the 0.5 s that are left.
            using var vault = new StubVault(
                (request, _) => request == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NotFound,
                delay: request => request == 1 ? TimeSpan.Zero : TimeSpan.FromSeconds(3));
            var logger = new RecordingLogger();
            var watch = Stopwatch.StartNew();

            var load = () => Build(vault.Address, TimeSpan.FromSeconds(1.5), logger);

            load.Should().Throw<TimeoutException>();
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2.5));
            vault.Requests.Should().Be(2);
            logger.Warnings.Should().ContainSingle();
        }

        [Fact]
        public void StartupTimeout_KeepsTheTokenWhenLoginWorkedAndAReadFailed()
        {
            // AppRole login works; the first read of the secret answers 503, the next one answers.
            var reads = 0;
            using var vault = new StubVault((_, path) => path.EndsWith("/login", StringComparison.Ordinal)
                ? HttpStatusCode.OK
                : Interlocked.Increment(ref reads) == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NotFound);
            var logger = new RecordingLogger();

            var configuration = Build(vault.Address, TimeSpan.FromSeconds(30), logger, "role", "single-use-secret");

            configuration.AsEnumerable().Should().BeEmpty();
            vault.Logins.Should().Be(1);
            logger.Warnings.Should().ContainSingle().Which.Should().Contain("HTTP 503");
        }

        [Fact]
        public void StartupTimeout_LogsInAgainAfterAFailedLogin()
        {
            // The first login answers 503; VaultSharp keeps that failure unless the token is reset.
            using var vault = new StubVault((request, path) => path.EndsWith("/login", StringComparison.Ordinal)
                ? request == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK
                : HttpStatusCode.NotFound);
            var logger = new RecordingLogger();

            var configuration = Build(vault.Address, TimeSpan.FromSeconds(30), logger, "role", "secret");

            configuration.AsEnumerable().Should().BeEmpty();
            vault.Logins.Should().Be(2);
            logger.Warnings.Should().ContainSingle();
        }

        [Fact]
        public void StartupTimeout_DoesNotRetryATlsFailure()
        {
            // TLS against a plain HTTP endpoint: the handshake fails, which waiting won't fix.
            using var vault = new StubVault(_ => HttpStatusCode.NotFound);
            var logger = new RecordingLogger();
            var watch = Stopwatch.StartNew();

            var load = () => Build(vault.Address.Replace("http://", "https://"), TimeSpan.FromSeconds(30), logger);

            load.Should().Throw<HttpRequestException>();
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
            logger.Warnings.Should().BeEmpty();
        }

        [Fact]
        public void StartupTimeout_RetriesAnUnreachableVault()
        {
            var address = $"http://127.0.0.1:{FreePort()}";
            var logger = new RecordingLogger();

            var load = () => Build(address, TimeSpan.FromSeconds(2.5), logger);

            load.Should().Throw<HttpRequestException>();
            logger.Warnings.Should().ContainSingle().Which.Should().Contain("connection failed").And.NotContain("127.0.0.1");
        }

        [Fact]
        public void StartupTimeout_RecoversOnceVaultAnswers()
        {
            // 503 twice, then an empty secret: the third attempt loads.
            using var vault = new StubVault(request => request <= 2 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.NotFound);
            var logger = new RecordingLogger();

            var configuration = Build(vault.Address, TimeSpan.FromSeconds(30), logger);

            configuration.AsEnumerable().Should().BeEmpty();
            logger.Warnings.Should().HaveCount(2);
        }

        [Fact]
        public void StartupTimeout_DoesNotApplyToReloads()
        {
            var ready = true;
            using var vault = new StubVault(_ => ready ? HttpStatusCode.NotFound : HttpStatusCode.ServiceUnavailable);
            var logger = new RecordingLogger();
            var configuration = Build(vault.Address, TimeSpan.FromSeconds(30), logger);
            var provider = configuration.Providers.OfType<VaultConfigurationProvider>().Single();
            ready = false;
            var watch = Stopwatch.StartNew();

            var reload = () => provider.Load();

            reload.Should().Throw<VaultApiException>().Which.HttpStatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
            logger.Warnings.Should().BeEmpty();
        }

        internal static IConfigurationRoot Build(string address, TimeSpan startupTimeout, ILogger logger, string? roleId = null, string? secretId = null) =>
            new ConfigurationBuilder()
                .AddVaultConfiguration(
                    () => roleId is null
                        ? new VaultOptions(address, "root") { StartupTimeout = startupTimeout }
                        : new VaultOptions(address, new AppRoleAuthMethodInfo(roleId, secretId)) { StartupTimeout = startupTimeout },
                    "test",
                    "secret",
                    logger)
                .Build();

        internal static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
    }

    /// <summary>
    /// A local HTTP endpoint standing in for Vault. The status function gets the 1-based request number; a 200 or a 404
    /// answers with an empty JSON object, anything else with Vault's error body. With a target, a 200 forwards the
    /// request there instead, so a real Vault can sit behind a stand-in that is sealed for a while.
    /// </summary>
    internal sealed class StubVault : IDisposable
    {
        private readonly HttpListener listener = new();
        private readonly Func<int, string, HttpStatusCode> status;
        private readonly Func<int, TimeSpan>? delay;
        private readonly HttpClient? forward;
        private readonly CancellationTokenSource stop = new();
        private int requests;
        private int logins;

        public StubVault(Func<int, HttpStatusCode> status, string? forwardTo = null)
            : this((request, _) => status(request), forwardTo)
        {
        }

        /// <summary>
        /// The status function also gets the request path; the delay function, if any, says how long to wait before
        /// answering each request.
        /// </summary>
        public StubVault(Func<int, string, HttpStatusCode> status, string? forwardTo = null, Func<int, TimeSpan>? delay = null)
        {
            this.status = status;
            this.delay = delay;
            this.Address = $"http://127.0.0.1:{StartupTimeoutTests.FreePort()}";
            this.listener.Prefixes.Add(this.Address + "/");
            this.listener.Start();
            if (forwardTo is not null)
            {
                this.forward = new HttpClient { BaseAddress = new Uri(forwardTo) };
            }

            _ = Task.Run(this.ServeAsync);
        }

        public string Address { get; }

        public int Requests => Volatile.Read(ref this.requests);

        public int Logins => Volatile.Read(ref this.logins);

        public void Dispose()
        {
            this.stop.Cancel();
            this.listener.Close();
            this.forward?.Dispose();
            this.stop.Dispose();
        }

        private async Task ServeAsync()
        {
            while (!this.stop.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await this.listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                _ = this.AnswerAsync(context);
            }
        }

        private async Task AnswerAsync(HttpListenerContext context)
        {
            var request = Interlocked.Increment(ref this.requests);
            var path = context.Request.Url?.AbsolutePath ?? string.Empty;
            var login = path.EndsWith("/login", StringComparison.Ordinal);
            if (login)
            {
                Interlocked.Increment(ref this.logins);
            }

            var code = this.status(request, path);
            try
            {
                if (this.delay?.Invoke(request) is { } wait && wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, this.stop.Token);
                }

                if (code == HttpStatusCode.OK && this.forward is not null)
                {
                    await this.ForwardAsync(context);
                }
                else
                {
                    context.Response.StatusCode = (int)code;
                    context.Response.ContentType = "application/json";
                    var body = code is HttpStatusCode.OK && login
                        ? "{\"auth\":{\"client_token\":\"stub-token\",\"policies\":[\"default\"],\"lease_duration\":3600,\"renewable\":true}}"
                        : code is HttpStatusCode.OK or HttpStatusCode.NotFound ? "{\"errors\":[]}" : "{\"errors\":[\"stub\"]}";
                    await using var writer = new StreamWriter(context.Response.OutputStream);
                    await writer.WriteAsync(body);
                }
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or OperationCanceledException or IOException)
            {
                // The client gave up or the stub stopped.
            }
            finally
            {
                try
                {
                    context.Response.Close();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                {
                }
            }
        }

        private async Task ForwardAsync(HttpListenerContext context)
        {
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), context.Request.RawUrl);
            foreach (var name in new[] { "X-Vault-Token", "X-Vault-Namespace", "Authorization" })
            {
                if (context.Request.Headers[name] is { } value)
                {
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }

            if (context.Request.HasEntityBody)
            {
                using var reader = new StreamReader(context.Request.InputStream);
                request.Content = new StringContent(await reader.ReadToEndAsync(), System.Text.Encoding.UTF8, "application/json");
            }

            using var response = await this.forward!.SendAsync(request);
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = "application/json";
            await response.Content.CopyToAsync(context.Response.OutputStream);
        }
    }

    internal sealed class RecordingLogger : ILogger
    {
        private readonly ConcurrentQueue<string> warnings = new();

        public IReadOnlyList<string> Warnings => this.warnings.ToList();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                this.warnings.Enqueue(formatter(state, exception));
            }
        }
    }
}
