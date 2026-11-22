using System.Net.NetworkInformation;
using Flowmingo.Core.Retry;
using Flowmingo.WinKit.Settings;

namespace Flowmingo.Win.SystemServices;

/// <summary>
/// Monitors Windows network availability transitions (offline -&gt; online) to wake queued retries immediately.
/// </summary>
public sealed class WinNetworkMonitor : INetworkMonitor
{
    private readonly object _gate = new();
    private bool _started;
    private bool _disposed;
    private bool _isOnline = NetworkInterface.GetIsNetworkAvailable();

    public event EventHandler<ConnectivityChangedEventArgs>? ConnectivityChanged;

    public bool IsOnline
    {
        get
        {
            lock (_gate)
            {
                return _isOnline;
            }
        }
    }

    public void StartMonitoring()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
            {
                return;
            }

            _started = true;
            _isOnline = NetworkInterface.GetIsNetworkAvailable();
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        }
    }

    public void StopMonitoring()
    {
        lock (_gate)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_started)
            {
                _started = false;
                NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            }
        }
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        lock (_gate)
        {
            _isOnline = e.IsAvailable;
        }

        NetworkConnectivity connectivity = e.IsAvailable
            ? NetworkConnectivity.Online
            : NetworkConnectivity.Offline;
        ConnectivityChanged?.Invoke(this, new ConnectivityChangedEventArgs(connectivity));
    }
}
