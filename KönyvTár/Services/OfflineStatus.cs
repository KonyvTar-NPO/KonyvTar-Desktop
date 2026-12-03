using System;

namespace KönyvTár.Services;

public static class OfflineStatus
{
    public static event Action<bool>? Changed;

    public static bool IsOffline { get; private set; }

    public static void SetOffline(bool value)
    {
        if (IsOffline == value)
            return;
        IsOffline = value;
        Changed?.Invoke(value);
    }
}
