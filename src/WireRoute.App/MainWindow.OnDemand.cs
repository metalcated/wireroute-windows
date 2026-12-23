using Windows.Networking.Connectivity;
using WireRoute.App.Interop;
using WireRoute.App.Models;
using WireRoute.Storage;

namespace WireRoute.App;

public sealed partial class MainWindow
{
    private readonly SemaphoreSlim onDemandGate = new(1, 1);
    private DateTimeOffset nextOnDemandAttempt = DateTimeOffset.MinValue;
    private bool isMonitoringNetworks;

    private void StartOnDemandMonitoring()
    {
        if (isMonitoringNetworks)
        {
            return;
        }
        NetworkInformation.NetworkStatusChanged += NetworkStatusChanged;
        isMonitoringNetworks = true;
        StartAutomaticProfilePolling();
    }

    private void StopOnDemandMonitoring()
    {
        if (!isMonitoringNetworks)
        {
            return;
        }
        NetworkInformation.NetworkStatusChanged -= NetworkStatusChanged;
        isMonitoringNetworks = false;
        automaticTimer?.Stop();
    }

    private void NetworkStatusChanged(object sender)
    {
        _ = DispatcherQueue.TryEnqueue(() => _ = EvaluateOnDemandAsync());
    }

    private async Task EvaluateOnDemandAsync()
    {
        if (!automaticSettingsLoaded || !automaticProfilesLoaded || isExiting) return;
        if (appSettings.AutomaticProfiles.Enabled)
        {
            await EvaluateAutomaticProfilesAsync();
            return;
        }
        if (appSettings.SingleProfileOnDemandSuspended) return;
        if (DateTimeOffset.UtcNow < nextOnDemandAttempt
            || activeModal is not null
            || Profiles.Any(profile => profile.IsTransitioning)
            || !await onDemandGate.WaitAsync(0))
        {
            return;
        }

        try
        {
            var connections = NetworkInformation.GetConnectionProfiles()
                .Where(profile =>
                    profile.GetNetworkConnectivityLevel() != NetworkConnectivityLevel.None)
                .ToArray();
            var hasWiFi = connections.Any(profile =>
                profile.IsWlanConnectionProfile
                || profile.NetworkAdapter?.IanaInterfaceType == 71);
            var hasEthernet = connections.Any(profile =>
                profile.NetworkAdapter?.IanaInterfaceType == 6);
            bool MatchesCurrentNetwork(ProfileNavigationItem profile) =>
                profile.StoredProfile is not null
                && (profile.StoredProfile.OnDemandWiFi && hasWiFi
                    || profile.StoredProfile.OnDemandEthernet && hasEthernet);

            var activeOnDemandProfile = Profiles.FirstOrDefault(profile =>
                profile.IsStoredLocally
                && !profile.IsManaged
                && profile.IsActive
                && profile.StoredProfile is not null
                && (profile.StoredProfile.OnDemandWiFi || profile.StoredProfile.OnDemandEthernet));
            if (activeOnDemandProfile is not null
                && !MatchesCurrentNetwork(activeOnDemandProfile))
            {
                nextOnDemandAttempt = DateTimeOffset.UtcNow.AddMinutes(1);
                await RecordActivityAsync(
                    WireRouteActivityKind.OnDemandUnmatched,
                    activeOnDemandProfile,
                    "On-Demand no longer matches the current Windows network.");
                await ChangeLocalProfileStateAsync(activeOnDemandProfile);
                return;
            }

            if (Profiles.Any(profile => profile.IsActive))
            {
                return;
            }

            var candidate = Profiles.FirstOrDefault(profile =>
                profile.StoredProfile is not null
                && !profile.IsManaged
                && profile.InterfacePublicKey is not null
                && localTunnelController.GetState(profile.StoredProfile.TunnelName) == LocalTunnelState.Inactive
                && MatchesCurrentNetwork(profile));
            if (candidate is null)
            {
                return;
            }

            nextOnDemandAttempt = DateTimeOffset.UtcNow.AddMinutes(1);
            await RecordActivityAsync(
                WireRouteActivityKind.OnDemandMatched,
                candidate,
                "On-Demand matched the current Windows network.");
            await ChangeLocalProfileStateAsync(candidate);
        }
        catch (Exception exception)
        {
            await RecordActivityAsync(
                WireRouteActivityKind.TunnelError,
                null,
                "On-Demand evaluation failed: " + exception.Message);
        }
        finally
        {
            onDemandGate.Release();
        }
    }
}
