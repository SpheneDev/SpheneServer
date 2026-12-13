using SpheneShared.Utils;
using SpheneShared.Utils.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace SpheneShared.Services;

public class SpheneConfigurationServiceClient<T> : IHostedService, IConfigurationService<T> where T : class, ISpheneConfiguration
{
    private const int StartupRetryDelaySeconds = 5;
    private const int MaxStartupRetries = 24;

    private readonly IOptionsMonitor<T> _config;
    private readonly ConcurrentDictionary<string, object> _cachedRemoteProperties = new(StringComparer.Ordinal);
    private readonly ILogger<SpheneConfigurationServiceClient<T>> _logger;
    private readonly ServerTokenGenerator _serverTokenGenerator;
    private readonly CancellationTokenSource _updateTaskCts = new();
    private bool _initialized = false;
    private readonly HttpClient _httpClient;
    private string? _remoteFetchError;
    public event EventHandler ConfigChangedEvent;
    private IDisposable _onChanged;

    private Uri GetRoute(string key, string value)
    {
        if (_config.CurrentValue.GetType() == typeof(ServerConfiguration))
            return new Uri((_config.CurrentValue as ServerConfiguration).MainServerAddress, $"configuration/SpheneServerConfiguration/{nameof(SpheneServerConfigurationController.GetConfigurationEntry)}?key={key}&defaultValue={value}");
        if (_config.CurrentValue.GetType() == typeof(SpheneConfigurationBase))
            return new Uri((_config.CurrentValue as SpheneConfigurationBase).MainServerAddress, $"configuration/SpheneBaseConfiguration/{nameof(SpheneBaseConfigurationController.GetConfigurationEntry)}?key={key}&defaultValue={value}");
        if (_config.CurrentValue.GetType() == typeof(ServicesConfiguration))
            return new Uri((_config.CurrentValue as ServicesConfiguration).MainServerAddress, $"configuration/SpheneServicesConfiguration/{nameof(SpheneServicesConfigurationController.GetConfigurationEntry)}?key={key}&defaultValue={value}");
        if (_config.CurrentValue.GetType() == typeof(StaticFilesServerConfiguration))
            return new Uri((_config.CurrentValue as StaticFilesServerConfiguration).MainFileServerAddress, $"configuration/SpheneStaticFilesServerConfiguration/{nameof(SpheneStaticFilesServerConfigurationController.GetConfigurationEntry)}?key={key}&defaultValue={value}");

        throw new NotSupportedException("Config is not supported to be gotten remotely");
    }

    public SpheneConfigurationServiceClient(ILogger<SpheneConfigurationServiceClient<T>> logger, IOptionsMonitor<T> config, ServerTokenGenerator serverTokenGenerator)
    {
        _config = config;
        _logger = logger;
        _serverTokenGenerator = serverTokenGenerator;
        _httpClient = new();
        _onChanged = config.OnChange((c) => { ConfigChangedEvent?.Invoke(this, EventArgs.Empty); });
    }

    public bool IsMain => false;

    public T1 GetValueOrDefault<T1>(string key, T1 defaultValue)
    {
        var prop = _config.CurrentValue.GetType().GetProperty(key);
        if (prop == null) return defaultValue;
        if (prop.PropertyType != typeof(T1)) throw new InvalidCastException($"Invalid Cast: Property {key} is {prop.PropertyType}, wanted: {typeof(T1)}");
        bool isRemote = prop.GetCustomAttributes(typeof(RemoteConfigurationAttribute), inherit: true).Any();
        if (isRemote && _cachedRemoteProperties.TryGetValue(key, out var remotevalue))
        {
            return (T1)remotevalue;
        }

        var value = prop.GetValue(_config.CurrentValue);
        var defaultPropValue = prop.PropertyType.IsValueType ? Activator.CreateInstance(prop.PropertyType) : null;
        if (value == defaultPropValue) return defaultValue;
        return (T1)value;
    }

    public T1 GetValue<T1>(string key)
    {
        var prop = _config.CurrentValue.GetType().GetProperty(key);
        if (prop == null) throw new KeyNotFoundException(key);
        if (prop.PropertyType != typeof(T1)) throw new InvalidCastException($"Invalid Cast: Property {key} is {prop.PropertyType}, wanted: {typeof(T1)}");
        bool isRemote = prop.GetCustomAttributes(typeof(RemoteConfigurationAttribute), inherit: true).Any();
        if (isRemote && _cachedRemoteProperties.TryGetValue(key, out var remotevalue))
        {
            return (T1)remotevalue;
        }

        var value = prop.GetValue(_config.CurrentValue);
        return (T1)value;
    }

    public override string ToString()
    {
        var props = _config.CurrentValue.GetType().GetProperties();
        StringBuilder sb = new();
        foreach (var prop in props)
        {
            var isRemote = prop.GetCustomAttributes(typeof(RemoteConfigurationAttribute), true).Any();
            var getValueMethod = GetType().GetMethod(nameof(GetValue)).MakeGenericMethod(prop.PropertyType);
            var value = isRemote ? getValueMethod.Invoke(this, new[] { prop.Name }) : prop.GetValue(_config.CurrentValue);
            object? rendered = StringUtils.IsSensitiveProperty(prop.Name)
                ? "<redacted>"
                : FormatValue(value, prop.PropertyType);
            sb.AppendLine($"{prop.Name} (IsRemote: {isRemote}) => {rendered}");
        }
        return sb.ToString();
    }

    private static object? FormatValue(object? value, Type propertyType)
    {
        if (!typeof(IEnumerable).IsAssignableFrom(propertyType) || typeof(string).IsAssignableFrom(propertyType))
        {
            return value;
        }
        var enumVal = (IEnumerable?)value;
        var sb = new StringBuilder();
        if (enumVal != null)
        {
            foreach (var listVal in enumVal)
            {
                sb.Append(listVal).Append(", ");
            }
        }
        return sb.ToString();
    }

    private async Task<T1> GetValueFromRemote<T1>(string key, object defaultValue)
    {
        try
        {
            using HttpRequestMessage msg = new(HttpMethod.Get, GetRoute(key, Convert.ToString(defaultValue, CultureInfo.InvariantCulture)));
            msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _serverTokenGenerator.Token);
            using var response = await _httpClient.SendAsync(msg).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var content = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            _logger.LogDebug("Remote config {key} = {value}", key, StringUtils.IsSensitiveProperty(key) ? "<redacted>" : content);
            return JsonSerializer.Deserialize<T1>(content);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _remoteFetchError = ex.Message;
            _logger.LogDebug("Remote config {key}: fetch failed ({error})", key, ex.Message);
            return (T1)defaultValue;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failure Getting Remote Entry for {key}", key);
            return (T1)defaultValue;
        }
    }

    private async Task UpdateRemoteProperties(CancellationToken ct)
    {
        var startupRetries = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                _remoteFetchError = null;
                var properties = _config.CurrentValue.GetType().GetProperties();
                foreach (var prop in properties)
                {
                    try
                    {
                        if (!prop.GetCustomAttributes(typeof(RemoteConfigurationAttribute), true).Any()) continue;
                        var mi = GetType().GetMethod(nameof(GetValueFromRemote), BindingFlags.NonPublic | BindingFlags.Instance).MakeGenericMethod(prop.PropertyType);
                        var defaultValue = prop.PropertyType.IsValueType ? Activator.CreateInstance(prop.PropertyType) : null;
                        var task = (Task)mi.Invoke(this, new[] { prop.Name, defaultValue });
                        await task.ConfigureAwait(false);

                        var resultProperty = task.GetType().GetProperty("Result");
                        var resultValue = resultProperty.GetValue(task);

                        if (!Equals(resultValue, defaultValue))
                        {
                            var changed = !_cachedRemoteProperties.TryGetValue(prop.Name, out var existing) || !Equals(existing, resultValue);
                            _cachedRemoteProperties[prop.Name] = resultValue;
                            if (changed)
                            {
                                _logger.LogInformation("Remote config {key} updated to {value}", prop.Name,
                                    StringUtils.IsSensitiveProperty(prop.Name) ? "<redacted>" : resultValue);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error during getting property " + prop.Name);
                    }
                }

                if (_remoteFetchError != null)
                {
                    _logger.LogWarning("Remote configuration endpoint unreachable ({error}), remote entries use local config until next refresh", _remoteFetchError);
                }

                if (!_initialized)
                {
                    if (_remoteFetchError != null && startupRetries < MaxStartupRetries)
                    {
                        startupRetries++;
                        _logger.LogDebug("Retrying remote configuration fetch in {delay}s ({retry}/{max})",
                            StartupRetryDelaySeconds, startupRetries, MaxStartupRetries);
                        await Task.Delay(TimeSpan.FromSeconds(StartupRetryDelaySeconds), ct).ConfigureAwait(false);
                        continue;
                    }
                    _initialized = true;
                    _logger.LogInformation("Remote configuration initialized for {type}", typeof(T).Name);
                }

                _logger.LogDebug("Remote configuration snapshot:{newline}{snapshot}", Environment.NewLine, ToString());
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failure getting or updating properties from HTTP, retrying in 30min");
            }

            await Task.Delay(TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Starting SpheneConfigurationServiceClient");
        _ = UpdateRemoteProperties(_updateTaskCts.Token);
        while (!_initialized && !cancellationToken.IsCancellationRequested) await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _updateTaskCts.Cancel();
        _httpClient.Dispose();
        _onChanged?.Dispose();
        return Task.CompletedTask;
    }
}
