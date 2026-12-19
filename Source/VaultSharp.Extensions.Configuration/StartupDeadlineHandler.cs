namespace VaultSharp.Extensions.Configuration
{
    using System;
    using System.Diagnostics;
    using System.Globalization;
    using System.Net.Http;
    using System.Threading;
    using System.Threading.Tasks;

    /// <summary>
    /// Cancels a request to Vault that would run past the end of the startup budget, so that
    /// <see cref="VaultOptions.StartupTimeout"/> bounds the whole first load, a slow request included.
    /// Outside the first load no deadline is set and requests pass through unchanged.
    /// </summary>
    internal sealed class StartupDeadlineHandler : DelegatingHandler
    {
        private Stopwatch? budget;
        private TimeSpan timeout;

        public StartupDeadlineHandler(HttpMessageHandler innerHandler)
            : base(innerHandler)
        {
        }

        /// <summary>
        /// Starts the budget: until <see cref="Stop"/>, every request gets only the time that is left.
        /// </summary>
        public void Start(Stopwatch budget, TimeSpan timeout)
        {
            this.timeout = timeout;
            Volatile.Write(ref this.budget, budget);
        }

        /// <summary>
        /// Ends the budget, so later requests (reloads) are not cut short.
        /// </summary>
        public void Stop() => Volatile.Write(ref this.budget, null);

        /// <inheritdoc/>
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var started = Volatile.Read(ref this.budget);
            if (started is null)
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }

            var remaining = this.timeout - started.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw this.TimedOut(null);
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(remaining);
            try
            {
                return await base.SendAsync(request, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw this.TimedOut(e);
            }
        }

        private TimeoutException TimedOut(Exception? inner) =>
            new(string.Format(CultureInfo.InvariantCulture, "Vault was not ready within the startup timeout of {0:0.###} s.", this.timeout.TotalSeconds), inner);
    }
}
