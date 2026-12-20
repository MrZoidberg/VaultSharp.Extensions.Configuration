namespace VaultSharp.Extensions.Configuration
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.Linq;
    using System.Net;
    using System.Net.Http;
    using System.Security.Authentication;
    using System.Text;
    using System.Text.Json;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.Configuration;
    using Microsoft.Extensions.Logging;
    using VaultSharp;
    using VaultSharp.Core;
    using VaultSharp.V1.AuthMethods;
    using VaultSharp.V1.AuthMethods.AppRole;
    using VaultSharp.V1.AuthMethods.Token;
    using VaultSharp.V1.Commons;

    /// <summary>
    /// Vault configuration provider.
    /// </summary>
    public class VaultConfigurationProvider : ConfigurationProvider
    {
        private static readonly TimeSpan FirstStartupRetryDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan LongestStartupRetryDelay = TimeSpan.FromSeconds(15);

        private readonly ILogger? logger;
        private bool loaded;
        private StartupDeadlineHandler? startupDeadline;
        private IVaultClient? vaultClient;
        private readonly Dictionary<string, int> versionsCache;
        private readonly Dictionary<string, IDictionary<string, object>> dataCache;

        /// <summary>
        /// Initializes a new instance of the <see cref="VaultConfigurationProvider"/> class.
        /// </summary>
        /// <param name="source">Vault configuration source.</param>
        /// <param name="logger">Logger instance.</param>
        public VaultConfigurationProvider(VaultConfigurationSource source, ILogger? logger)
        {
            this.logger = logger;
            this.ConfigurationSource = source ?? throw new ArgumentNullException(nameof(source));
            this.versionsCache = new Dictionary<string, int>();
            this.dataCache = new Dictionary<string, IDictionary<string, object>>();
        }

        /// <summary>
        /// Gets <see cref="VaultConfigurationSource"/>.
        /// </summary>
        internal VaultConfigurationSource ConfigurationSource { get; private set; }

        /// <inheritdoc/>
        public override void Load()
        {
            try
            {
                if (this.vaultClient == null)
                {
                    IAuthMethodInfo? authMethod = null;
                    if (this.ConfigurationSource.Options.AuthMethod != null)
                    {
                        authMethod = this.ConfigurationSource.Options.AuthMethod;
                    }
                    else if (!string.IsNullOrEmpty(this.ConfigurationSource.Options.VaultRoleId) &&
                        !string.IsNullOrEmpty(this.ConfigurationSource.Options.VaultSecret))
                    {
                        this.logger?.LogDebug("VaultConfigurationProvider: using AppRole authentication");
                        authMethod = new AppRoleAuthMethodInfo(
                            this.ConfigurationSource.Options.VaultRoleId,
                            this.ConfigurationSource.Options.VaultSecret);
                    }
                    else if (!string.IsNullOrEmpty(this.ConfigurationSource.Options.VaultToken))
                    {
                        this.logger?.LogDebug("VaultConfigurationProvider: using Token authentication");
                        authMethod = new TokenAuthMethodInfo(this.ConfigurationSource.Options.VaultToken);
                    }

                    var vaultClientSettings = new VaultClientSettings(this.ConfigurationSource.Options.VaultAddress, authMethod)
                    {
                        UseVaultTokenHeaderInsteadOfAuthorizationHeader = true,
                        Namespace = this.ConfigurationSource.Options.Namespace,

                        PostProcessHttpClientHandlerAction = handler =>
                        {
                            if (handler is HttpClientHandler clientHandler)
                            {
                                if (this.ConfigurationSource.Options.AcceptInsecureConnection)
                                {
#if NETSTANDARD2_0
                                    clientHandler.ServerCertificateCustomValidationCallback = (message, cert, chain, sslPolicyErrors) => true;
#else
                                    clientHandler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
#endif
                                }
                                else if (this.ConfigurationSource.Options.ServerCertificateCustomValidationCallback != null)
                                {
                                    clientHandler.ServerCertificateCustomValidationCallback = this.ConfigurationSource.Options.ServerCertificateCustomValidationCallback;
                                }

                                this.ConfigurationSource.Options.PostProcessHttpClientHandlerAction?.Invoke(clientHandler);
                            }
                        },
                    };

                    if (this.ConfigurationSource.Options.StartupTimeout > TimeSpan.Zero)
                    {
                        // Lets StartupTimeout cut short a request that would outlast the first load's budget.
                        vaultClientSettings.MyHttpClientProviderFunc = handler =>
                            new HttpClient(this.startupDeadline = new StartupDeadlineHandler(handler));
                    }

                    this.vaultClient = new VaultClient(vaultClientSettings);
                }

                var hasChanges = this.loaded || this.ConfigurationSource.Options.StartupTimeout <= TimeSpan.Zero
                    ? this.LoadVaultDataAsync(this.vaultClient)
                        .ConfigureAwait(false)
                        .GetAwaiter()
                        .GetResult()
                    : this.LoadWaitingForVault(this.vaultClient, this.ConfigurationSource.Options.StartupTimeout);
                this.loaded = true;

                if (hasChanges)
                {
                    this.OnReload();
                }

            }
            catch (Exception e) when (e is VaultApiException || e is System.Net.Http.HttpRequestException || e is TimeoutException)
            {
                this.logger?.Log(LogLevel.Error, e, "Cannot load configuration from Vault");
                throw;
            }
        }

        /// <summary>
        /// This will fetch the vault token again before the new operation.
        /// Use IConfiguration object: configurationRoot.Providers.OfType&lt;VaultConfigurationProvider&lt;().FirstOrDefault().ResetToken();
        /// See https://github.com/rajanadar/VaultSharp/blob/34ab400c2a295f4a81d97fc5d65f38509c7e0f05/README.md?plain=1#L92
        /// </summary>
        public void ResetToken() => this.vaultClient?.V1.Auth.ResetVaultToken();

        /// <summary>
        /// Whether a failure may pass once Vault is up, unsealed or reachable: a transport failure other than a TLS
        /// failure, a client timeout, or HTTP 502, 503 or 504. Anything else, such as a wrong token, a missing policy or
        /// an untrusted certificate, will not fix itself.
        /// </summary>
        private static bool IsTransient(Exception exception) => exception switch
        {
            VaultApiException api => api.HttpStatusCode is HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout,
            HttpRequestException => !IsTlsFailure(exception),
            TaskCanceledException => true,
            _ => false,
        };

        private static bool IsTlsFailure(Exception exception)
        {
            for (var inner = exception.InnerException; inner != null; inner = inner.InnerException)
            {
                if (inner is AuthenticationException
                    || inner is WebException { Status: WebExceptionStatus.TrustFailure or WebExceptionStatus.SecureChannelFailure })
                {
                    return true;
                }
            }

            return false;
        }

        // The reason alone: an exception's message can carry the address and its query.
        private static string Describe(Exception exception) => exception switch
        {
            VaultApiException api when api.HttpStatusCode == HttpStatusCode.ServiceUnavailable => "HTTP 503 (sealed or unavailable)",
            VaultApiException api => $"HTTP {(int)api.HttpStatusCode}",
            HttpRequestException => "connection failed",
            TaskCanceledException => "request timed out",
            _ => exception.GetType().Name,
        };

        private bool LoadWaitingForVault(IVaultClient vaultClient, TimeSpan timeout)
        {
            // One budget for the whole first load: logins, reads and the waits between them.
            var budget = Stopwatch.StartNew();
            this.startupDeadline?.Start(budget, timeout);
            try
            {
                var delay = FirstStartupRetryDelay;
                var loggedIn = false;
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (!loggedIn)
                        {
                            this.LogIn(vaultClient);
                            loggedIn = true;
                        }

                        return this.LoadVaultDataAsync(vaultClient)
                            .ConfigureAwait(false)
                            .GetAwaiter()
                            .GetResult();
                    }
                    catch (Exception e) when (IsTransient(e) && budget.Elapsed + delay < timeout)
                    {
                        this.logger?.LogWarning(
                            "VaultConfigurationProvider: Vault is not ready (attempt {Attempt}): {Reason}; retrying in {Delay} s",
                            attempt,
                            Describe(e),
                            delay.TotalSeconds);
                    }

                    Thread.Sleep(delay);
                    delay = delay + delay < LongestStartupRetryDelay ? delay + delay : LongestStartupRetryDelay;
                }
            }
            finally
            {
                this.startupDeadline?.Stop();
            }
        }

        // Logs in once. Only a failed login is reset, because VaultSharp keeps the failure; a token from a login that
        // worked is kept for the next attempt, so a single-use SecretID is not spent twice.
        private void LogIn(IVaultClient vaultClient)
        {
            try
            {
                vaultClient.V1.Auth.PerformImmediateLogin()
                    .ConfigureAwait(false)
                    .GetAwaiter()
                    .GetResult();
            }
            catch
            {
                vaultClient.V1.Auth.ResetVaultToken();
                throw;
            }
        }

        private async Task<bool> LoadVaultDataAsync(IVaultClient vaultClient)
        {
            var hasChanges = false;
            var currentKeys = new List<string>();
            var keysToUpdate = new Dictionary<string, (object Data, int Version)>();
            
            await foreach (var secretData in this.ReadKeysAsync(vaultClient, this.ConfigurationSource.BasePath))
            {
                this.logger?.LogDebug($"VaultConfigurationProvider: got Vault data with key `{secretData.Key}`");

                var key = secretData.Key;
                var len = this.ConfigurationSource.BasePath.TrimStart('/').Length;
                key = key.TrimStart('/').Substring(len).TrimStart('/').Replace('/', ':');
                key = this.ReplaceTheAdditionalCharactersForConfigurationPath(key);

                if (this.ConfigurationSource.Options.KeyPrefix != null)
                {
                    if (string.IsNullOrEmpty(key))
                    {
                        key = this.ConfigurationSource.Options.KeyPrefix;
                    }
                    else
                    {
                        key = this.ConfigurationSource.Options.KeyPrefix + ":" + key;
                    }
                }
                
                currentKeys.Add(key);
                var data = secretData.SecretData.Data;

                var shouldSetValue = true;
                if (this.versionsCache.TryGetValue(key, out var currentVersion))
                {
                    shouldSetValue = secretData.SecretData.Metadata.Version > currentVersion;
                    var keyMsg = shouldSetValue ? "has new version" : "is outdated";
                    this.logger?.LogDebug($"VaultConfigurationProvider: Data for key `{secretData.Key}` {keyMsg}");
                }

                if (shouldSetValue)
                {
                    keysToUpdate[key] = (data, secretData.SecretData.Metadata.Version);
                }
            }

            var keysToRemove = GetRemovedKeys(this.versionsCache.Keys, currentKeys, StringComparer.Ordinal);
            if (keysToUpdate.Count > 0 || keysToRemove.Count > 0)
            {
                // Build separately so a failed conversion leaves the previous configuration intact.
                var previousData = this.Data;
                this.Data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    foreach (var key in currentKeys)
                    {
                        var data = keysToUpdate.TryGetValue(key, out var update)
                            ? (IDictionary<string, object>)update.Data
                            : this.dataCache[key];
                        this.SetData(data, this.ConfigurationSource.Options.OmitVaultKeyName ? string.Empty : key);
                    }
                }
                catch
                {
                    this.Data = previousData;
                    throw;
                }

                foreach (var kvp in keysToUpdate)
                {
                    this.dataCache[kvp.Key] = (IDictionary<string, object>)kvp.Value.Data;
                    this.versionsCache[kvp.Key] = kvp.Value.Version;
                }

                foreach (var removedKey in keysToRemove)
                {
                    this.versionsCache.Remove(removedKey);
                    this.dataCache.Remove(removedKey);
                    this.logger?.LogDebug($"VaultConfigurationProvider: key `{removedKey}` was removed from Vault");
                }

                hasChanges = true;
            }

            return hasChanges;
        }

        private static List<string> GetRemovedKeys(IEnumerable<string> cachedKeys, IEnumerable<string> currentKeys, IEqualityComparer<string> comparer)
        {
            return cachedKeys.Except(currentKeys, comparer).ToList();
        }

        private void SetData<TValue>(IEnumerable<KeyValuePair<string, TValue>> data, string? key)
        {
            foreach (var pair in data)
            {
                var nestedKey = string.IsNullOrEmpty(key) ? pair.Key : $"{key}:{pair.Key}";
                nestedKey = this.ReplaceTheAdditionalCharactersForConfigurationPath(nestedKey);

                JsonElement nestedValue;
                if (pair.Value == null)
                {
                    using var doc = JsonDocument.Parse("null");
                    nestedValue = doc.RootElement.Clone();
                }
                else
                {
                    nestedValue = (JsonElement)(object)pair.Value!;
                }
                
                this.SetItemData(nestedKey, nestedValue);
            }
        }

        private void SetItemData(string nestedKey, JsonElement nestedValue)
        {
            switch ((nestedValue).ValueKind)
            {
                case JsonValueKind.Object:
                    var jObject = nestedValue.EnumerateObject().ToDictionary(x => x.Name, x => x.Value).ToList();
                    if (jObject != null)
                    {
                        this.SetData(jObject, nestedKey);
                    }
                    break;
                case JsonValueKind.Array:
                    var array = nestedValue.EnumerateArray();
                    for(var i = 0; i < array.Count(); i++)
                    {
                        var arrElement = array.ElementAt(i);

                        if (arrElement.ValueKind == JsonValueKind.Array)
                        {
                            this.SetData(new[] { new KeyValuePair<string, JsonElement?>($"{nestedKey}:{i}", arrElement) }, null);
                        }
                        else if (arrElement.ValueKind == JsonValueKind.Object)
                        {
                            this.SetData(new[] { new KeyValuePair<string, JsonElement?>($"{nestedKey}:{i}", arrElement) }, null);
                        }
                        else
                        {
                            this.SetItemData($"{nestedKey}:{i}", arrElement);
                        }
                    }
                    break;
                case JsonValueKind.String:
                    this.Set(nestedKey, nestedValue.GetString());
                    break;
                case JsonValueKind.Number:
                    this.Set(nestedKey, nestedValue.GetDecimal().ToString(CultureInfo.InvariantCulture));
                    break;
                case JsonValueKind.True:
                    this.Set(nestedKey, true.ToString());
                    break;
                case JsonValueKind.False:
                    this.Set(nestedKey, false.ToString());
                    break;
                case JsonValueKind.Null:
                    this.Set(nestedKey, null);
                    break;
                default:
                    break;
            }
        }

        private async IAsyncEnumerable<KeyedSecretData> ReadKeysAsync(IVaultClient vaultClient, string path)
        {
            Secret<ListInfo>? keys = null;
            var folderPath = path;

            if (this.ConfigurationSource.Options.AlwaysAddTrailingSlashToBasePath && folderPath.EndsWith("/", StringComparison.InvariantCulture) == false)
            {
                folderPath += "/";
            }

            if (folderPath.EndsWith("/", StringComparison.InvariantCulture))
            {
                try
                {
                    keys = await vaultClient.V1.Secrets.KeyValue.V2.ReadSecretPathsAsync(folderPath, this.ConfigurationSource.MountPoint).ConfigureAwait(false);
                }
                catch (VaultApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
                {
                    // this is key, not a folder
                }
            }

            if (keys != null)
            {
                foreach (var key in keys.Data.Keys)
                {
                    var keyData = this.ReadKeysAsync(vaultClient, folderPath + key);
                    await foreach (var secretData in keyData)
                    {
                        yield return secretData;
                    }
                }
            }

            var valuePath = path;
            if (valuePath.EndsWith("/", StringComparison.InvariantCulture) == true)
            {
                valuePath = valuePath.TrimEnd('/');
            }

            KeyedSecretData? keyedSecretData = null;
            try
            {
                var secretData = await vaultClient.V1.Secrets.KeyValue.V2.ReadSecretAsync(valuePath, null, this.ConfigurationSource.MountPoint)
                    .ConfigureAwait(false);
                keyedSecretData = new KeyedSecretData(valuePath, secretData.Data);
            }
            catch (VaultApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                // this is folder, not a key
            }

            if (keyedSecretData != null)
            {
                yield return keyedSecretData;
            }
        }

        private string ReplaceTheAdditionalCharactersForConfigurationPath(string inputKey)
        {
            if (!this.ConfigurationSource.Options.AdditionalStringsForConfigurationPath.Any())
            {
                return inputKey;
            }

            var outputKey = new StringBuilder(inputKey);

            foreach (var c in this.ConfigurationSource.Options.AdditionalStringsForConfigurationPath)
            {
                outputKey.Replace(c, ":");
            }

            return outputKey.ToString();
        }

        private class KeyedSecretData
        {
            public KeyedSecretData(string key, SecretData secretData)
            {
                this.Key = key;
                this.SecretData = secretData;
            }

            public string Key { get; }

            public SecretData SecretData { get; }
        }
    }
}
