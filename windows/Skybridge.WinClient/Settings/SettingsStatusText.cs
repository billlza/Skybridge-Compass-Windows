using System;
using Microsoft.Windows.ApplicationModel.Resources;

namespace Skybridge.WinClient.Settings;

internal sealed class SettingsStatusText
{
    private readonly ResourceLoader _resources = new();

    internal string this[string key]
    {
        get
        {
            var value = _resources.GetString(key);
            return !string.IsNullOrWhiteSpace(value) ? value
                : throw new InvalidOperationException($"Missing settings resource '{key}'.");
        }
    }
}
