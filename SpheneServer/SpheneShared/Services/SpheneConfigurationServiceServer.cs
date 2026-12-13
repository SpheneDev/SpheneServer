using SpheneShared.Utils;
using SpheneShared.Utils.Configuration;
using Microsoft.Extensions.Options;
using System.Collections;
using System.Text;

namespace SpheneShared.Services;

public sealed class SpheneConfigurationServiceServer<T> : IDisposable, IConfigurationService<T> where T : class, ISpheneConfiguration
{
    private readonly IOptionsMonitor<T> _config;
    private bool _disposed;

    public bool IsMain => true;
    public event EventHandler ConfigChangedEvent;
    private IDisposable _onChanged;

    public SpheneConfigurationServiceServer(IOptionsMonitor<T> config)
    {
        _config = config;
        _onChanged = config.OnChange((c) => { ConfigChangedEvent?.Invoke(this, EventArgs.Empty); });
    }

    public T1 GetValueOrDefault<T1>(string key, T1 defaultValue)
    {
        return _config.CurrentValue.GetValueOrDefault<T1>(key, defaultValue);
    }

    public T1 GetValue<T1>(string key)
    {
        return _config.CurrentValue.GetValue<T1>(key);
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _onChanged.Dispose();
        _disposed = true;
    }
}
