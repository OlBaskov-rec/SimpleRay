using System.Diagnostics;
using System.Net.NetworkInformation;
using SimpleRay.App.Infrastructure;
using SimpleRay.Core.Config;

namespace SimpleRay.App.ViewModels;

/// <summary>Elapsed time and Windows TUN interface counters for the current engine run.</summary>
public sealed class ConnectionSession : ObservableObject
{
    private readonly Stopwatch _clock = new();
    private readonly string _adapterName = new GeneratorOptions().TunInterfaceName;
    private NetworkInterface? _adapter;
    private (long Received, long Sent)? _baseline;
    private string _received = "—";
    private string _sent = "—";

    public string Received { get => _received; private set => SetField(ref _received, value); }
    public string Sent { get => _sent; private set => SetField(ref _sent, value); }
    public string Duration
    {
        get
        {
            var time = _clock.Elapsed;
            return $"{(long)time.TotalHours:00}:{time.Minutes:00}:{time.Seconds:00}";
        }
    }

    internal void Start()
    {
        Stop();
        _clock.Restart();
        Refresh();
    }

    internal void Stop()
    {
        _clock.Reset();
        _adapter = null;
        _baseline = null;
        Received = Sent = "—";
        OnPropertyChanged(nameof(Duration));
    }

    internal void Refresh()
    {
        OnPropertyChanged(nameof(Duration));
        try
        {
            _adapter ??= NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(adapter =>
                string.Equals(adapter.Name, _adapterName, StringComparison.OrdinalIgnoreCase));
            if (_adapter is null) return;
            var stats = _adapter.GetIPStatistics();
            long received = stats.BytesReceived, sent = stats.BytesSent;
            if (_baseline is not { } baseline || received < baseline.Received || sent < baseline.Sent)
                _baseline = (received, sent);
            Received = SubscriptionText.FormatBytes(received - _baseline.Value.Received);
            Sent = SubscriptionText.FormatBytes(sent - _baseline.Value.Sent);
        }
        catch (NetworkInformationException)
        {
            // The adapter can disappear while the engine is reconnecting.
            _adapter = null;
            _baseline = null;
            Received = Sent = "—";
        }
    }
}
