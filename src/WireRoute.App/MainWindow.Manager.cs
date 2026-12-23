using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WireRoute.App.Interop;
using WireRoute.App.Models;
using WireRoute.Core.Manager;
using WireRoute.Core.Profiles;
using WireRoute.Core.Routing;
using WireRoute.Storage;

namespace WireRoute.App;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource managerCancellation = new();
    private ManagerCapabilities? managerCapabilities;

    private async Task InitializeManagerAsync()
    {
        if (managerClient is null)
        {
            if (managerLaunchError is not null)
            {
                await ShowMessageAsync("Tunnel manager is unavailable", managerLaunchError);
            }

            UpdateRouterOSManagerAvailability();
            return;
        }

        try
        {
            var version = typeof(App).Assembly.GetName().Version?.ToString() ?? "0.0.0";
            var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            var hello = await managerClient.HelloAsync(
                version,
                architecture,
                managerCancellation.Token);
            managerCapabilities = hello.Capabilities;
            await RefreshManagerProfilesAsync();
            UpdateRouterOSManagerAvailability();
            _ = ReadManagerEventsAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            managerCapabilities = null;
            UpdateRouterOSManagerAvailability();
            await ShowMessageAsync("Tunnel manager is unavailable", exception.Message);
        }
    }

    private async Task RefreshManagerProfilesAsync()
    {
        if (managerClient is null || managerCapabilities?.CanListProfiles != true)
        {
            return;
        }

        var response = await managerClient.RequestAsync<ManagerListProfilesRequest, ManagerListProfilesResponse>(
            ManagerMethods.ListProfiles,
            new ManagerListProfilesRequest(),
            managerCancellation.Token);
        var managerNames = response.Profiles.Select(profile => profile.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var index = Profiles.Count - 1; index >= 0; index--)
        {
            if (Profiles[index].ManagerName is not null && !managerNames.Contains(Profiles[index].ManagerName!))
            {
                Profiles.RemoveAt(index);
            }
        }

        foreach (var summary in response.Profiles)
        {
            var existing = Profiles.FirstOrDefault(item =>
                item.ManagerName?.Equals(summary.Name, StringComparison.OrdinalIgnoreCase) == true);
            if (existing is null)
            {
                Profiles.Add(new ProfileNavigationItem(summary));
            }
            else
            {
                existing.UpdateSummary(summary);
            }
        }

        UpdateRouterOSRecoveryAction();
    }

    private async Task ReadManagerEventsAsync()
    {
        if (managerClient is null)
        {
            return;
        }

        try
        {
            while (!managerCancellation.IsCancellationRequested)
            {
                var managerEvent = await managerClient.ReadEventAsync(managerCancellation.Token);
                switch (managerEvent.Event)
                {
                    case ManagerEvents.ProfilesChanged:
                        await RefreshManagerProfilesAsync();
                        break;
                    case ManagerEvents.TunnelStateChanged:
                        var state = managerEvent.GetRequiredPayload<ManagerTunnelStateChangedEvent>();
                        UpdateManagerProfileState(state.Name, state.State);
                        break;
                    case ManagerEvents.ManagerStopping:
                        managerCapabilities = null;
                        UpdateRouterOSManagerAvailability();
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            managerCapabilities = null;
            UpdateRouterOSManagerAvailability();
        }
    }

    private void UpdateManagerProfileState(string managerName, ManagerTunnelState state)
    {
        var item = Profiles.FirstOrDefault(value =>
            value.ManagerName?.Equals(managerName, StringComparison.OrdinalIgnoreCase) == true);
        if (item is null)
        {
            return;
        }

        item.UpdateState(state);
        var index = Profiles.IndexOf(item);
        Profiles.RemoveAt(index);
        Profiles.Insert(index, item);
        if (ReferenceEquals(selectedProfile, item))
        {
            ProfilesList.SelectedItem = item;
            SetProfileManagerControls(item);
        }
        UpdateTrayIconAppearance();
    }

    private void SetProfileManagerControls(ProfileNavigationItem item)
    {
        ToolTipService.SetToolTip(
            ProfileStorageStatusText,
            item.IsManaged
                ? "Saved securely by the WireRoute tunnel manager"
                : item.IsStoredLocally
                    ? "Saved securely on this PC with Windows DPAPI"
                    : "Imported locally for review");
        if (item.IsStoredLocally && !item.IsManaged)
        {
            item.UpdateState(localTunnelController.GetState(item.StoredProfile!.TunnelName));
            ProfileStorageStatusText.Text = item.Status;
            ProfileConnectButton.IsEnabled = localTunnelController.IsAvailable
                && item.LocalTunnelState is LocalTunnelState.Inactive or LocalTunnelState.Active;
            ProfileConnectButton.Content = item.LocalTunnelState switch
            {
                LocalTunnelState.Active => "Deactivate",
                LocalTunnelState.Activating or LocalTunnelState.Deactivating => "Please wait…",
                _ => "Activate",
            };
            ToolTipService.SetToolTip(
                ProfileConnectButton,
                appSettings.PersistentTunnelService
                    ? "Activate with WireGuardNT as an automatic tunnel service that can survive sign-out and restart."
                    : "Activate with WireGuardNT. Windows asks for approval only when starting or stopping this tunnel.");
            return;
        }

        ProfileStorageStatusText.Text = item.Status;

        var canChangeState = item.ManagerState == ManagerTunnelState.Started
            ? managerCapabilities?.CanStopTunnels == true
            : managerCapabilities?.CanStartTunnels == true;
        ProfileConnectButton.IsEnabled = item.IsManaged
            && managerClient is not null
            && canChangeState
            && item.ManagerState is ManagerTunnelState.Stopped or ManagerTunnelState.Started;
        ProfileConnectButton.Content = item.ManagerState == ManagerTunnelState.Started
            ? "Deactivate"
            : item.ManagerState is ManagerTunnelState.Starting or ManagerTunnelState.Stopping
                ? "Please wait…"
                : "Activate";
        ToolTipService.SetToolTip(
            ProfileConnectButton,
            item.IsManaged
                ? "Connect or disconnect this profile through the privileged WireRoute tunnel service."
                : "Import this profile into the manager before connecting.");
    }

    private async void ProfileConnectButton_Click(object sender, RoutedEventArgs e)
    {
        var item = selectedProfile;
        if (item is null)
        {
            return;
        }

        ProfileConnectButton.IsEnabled = false;
        await ToggleProfileAsync(item);
    }

    private Task ToggleProfileAsync(ProfileNavigationItem item) =>
        item.IsStoredLocally && !item.IsManaged
            ? ToggleLocalProfileAsync(item)
            : ToggleManagerProfileAsync(item);

    private async Task ToggleLocalProfileAsync(ProfileNavigationItem item)
    {
        PauseAutomaticProfilesForManualControl();
        if (item.StoredProfile is null) return;
        var observedState = localTunnelController.GetState(item.StoredProfile.TunnelName);
        if (observedState is not (LocalTunnelState.Active or LocalTunnelState.Inactive)) return;
        await onDemandGate.WaitAsync();
        try
        {
            // A queued click expresses an intent, not a request to invert any
            // state that an in-flight automatic operation happens to produce.
            if (localTunnelController.GetState(item.StoredProfile.TunnelName) == observedState)
                await ChangeLocalProfileStateAsync(item);
        }
        finally { onDemandGate.Release(); }
    }

    private async Task ChangeLocalProfileStateAsync(ProfileNavigationItem item, bool automatic = false)
    {
        if (item.StoredProfile is null)
        {
            return;
        }

        var wasActive = localTunnelController.GetState(item.StoredProfile.TunnelName) == LocalTunnelState.Active;
        if (!wasActive && item.Profile?.Interface.HasHooks == true)
        {
            const string message =
                "This profile contains PreUp, PostUp, PreDown, or PostDown commands. "
                + "WireRoute does not execute imported scripts in service-free mode. "
                + "Remove the hook commands in Edit before activating the tunnel.";
            await RecordActivityAsync(WireRouteActivityKind.TunnelError, item, message);
            RestoreWindowFromTray();
            await ShowMessageAsync("Tunnel hooks are blocked", message);
            SetProfileManagerControls(item);
            return;
        }

        item.UpdateState(wasActive ? LocalTunnelState.Deactivating : LocalTunnelState.Activating);
        RefreshProfileListItem(item);
        try
        {
            if (wasActive)
            {
                await localTunnelController.StopAsync(item.StoredProfile, managerCancellation.Token);
            }
            else
            {
                if (item.InterfacePublicKey is null)
                    throw new InvalidOperationException(PrivateKeyError);
                await localTunnelController.StartAsync(
                    item.StoredProfile,
                    appSettings.PersistentTunnelService,
                    managerCancellation.Token);
            }
            item.UpdateState(localTunnelController.GetState(item.StoredProfile.TunnelName));
            await RecordActivityAsync(
                wasActive
                    ? WireRouteActivityKind.ProfileDeactivated
                    : WireRouteActivityKind.ProfileActivated,
                item,
                wasActive
                    ? "Disconnected the tunnel."
                    : appSettings.PersistentTunnelService
                        ? "Activated the tunnel with WireGuardNT as an automatic persistent service."
                        : "Activated the tunnel with WireGuardNT for the current session.");
        }
        catch (OperationCanceledException exception)
        {
            item.UpdateState(localTunnelController.GetState(item.StoredProfile.TunnelName));
            if (automatic) throw;
            await RecordActivityAsync(
                WireRouteActivityKind.TunnelError,
                item,
                "Windows elevation was canceled: " + exception.Message);
            RestoreWindowFromTray();
            await ShowMessageAsync("Tunnel approval was canceled", exception.Message);
        }
        catch (Exception exception)
        {
            item.UpdateState(localTunnelController.GetState(item.StoredProfile.TunnelName));
            if (automatic) throw;
            await RecordActivityAsync(
                WireRouteActivityKind.TunnelError,
                item,
                "Tunnel state change failed: " + exception.Message);
            RestoreWindowFromTray();
            await ShowMessageAsync("Tunnel state could not be changed", exception.Message);
        }
        finally
        {
            RefreshProfileListItem(item);
            if (ReferenceEquals(selectedProfile, item))
            {
                SetProfileManagerControls(item);
                await UpdateActivitySummaryAsync(item);
            }
        }
    }

    private void RefreshProfileListItem(ProfileNavigationItem item)
    {
        var index = Profiles.IndexOf(item);
        if (index < 0)
        {
            return;
        }

        Profiles.RemoveAt(index);
        Profiles.Insert(index, item);
        if (ReferenceEquals(selectedProfile, item))
        {
            ProfilesList.SelectedItem = item;
        }
        UpdateTrayIconAppearance();
    }

    private async Task ToggleManagerProfileAsync(ProfileNavigationItem item)
    {
        PauseAutomaticProfilesForManualControl();
        var observedState = item.ManagerState;
        if (observedState is not (ManagerTunnelState.Started or ManagerTunnelState.Stopped)) return;
        await onDemandGate.WaitAsync();
        try
        {
            if (item.ManagerState == observedState) await ChangeManagerProfileStateAsync(item);
        }
        finally { onDemandGate.Release(); }
    }

    private async Task ChangeManagerProfileStateAsync(ProfileNavigationItem item)
    {
        if (item.ManagerName is null || managerClient is null)
        {
            return;
        }

        try
        {
            var wasActive = item.ManagerState == ManagerTunnelState.Started;
            var method = wasActive
                ? ManagerMethods.StopTunnel
                : ManagerMethods.StartTunnel;
            var response = await managerClient.RequestAsync<ManagerTunnelCommandRequest, ManagerTunnelCommandResponse>(
                method,
                new ManagerTunnelCommandRequest(item.ManagerName),
                managerCancellation.Token);
            UpdateManagerProfileState(response.Name, response.State);
            await RecordActivityAsync(
                wasActive
                    ? WireRouteActivityKind.ProfileDeactivated
                    : WireRouteActivityKind.ProfileActivated,
                item,
                wasActive ? "Disconnected the tunnel." : "Activated the tunnel.");
        }
        catch (Exception exception)
        {
            await RecordActivityAsync(
                WireRouteActivityKind.TunnelError,
                item,
                "Tunnel state change failed: " + exception.Message);
            RestoreWindowFromTray();
            await ShowMessageAsync("Tunnel state could not be changed", exception.Message);
            if (ReferenceEquals(selectedProfile, item))
            {
                SetProfileManagerControls(item);
            }
        }
    }

    private async Task<ProfileNavigationItem> ImportGeneratedProfileAsync(
        string displayName,
        string wgQuickConfiguration,
        Guid profileId,
        string tunnelName)
    {
        if (managerClient is null || managerCapabilities?.CanImportProfiles != true)
        {
            var localProfile = WireGuardConfigParser.Parse(wgQuickConfiguration, tunnelName);
            var now = DateTimeOffset.UtcNow;
            var storedProfile = new WireRouteStoredProfile(
                profileId,
                displayName,
                wgQuickConfiguration,
                localProfile.DetectedRouteMode == TunnelRouteMode.Full
                    ? StoredTunnelRouteMode.Full
                    : StoredTunnelRouteMode.Split,
                localProfile.SuggestedSplitAllowedIps.Select(route => route.Notation).ToArray(),
                StoredDnsProtectionMode.Profile,
                null,
                null,
                Array.Empty<string>(),
                OnDemandEthernet: false,
                OnDemandWiFi: false,
                now,
                now)
            {
                ServiceName = tunnelName,
            };
            await profileStore.SaveAsync(storedProfile, managerCancellation.Token);
            var localItem = new ProfileNavigationItem(storedProfile, localProfile);
            Profiles.Add(localItem);
            await RecordActivityAsync(
                WireRouteActivityKind.RouterOSProfileCreated,
                localItem,
                "Generated and protected a client profile from RouterOS.");
            ProfilesList.SelectedItem = localItem;
            return localItem;
        }

        var result = await managerClient.RequestAsync<ManagerImportProfileRequest, ManagerImportProfileResponse>(
            ManagerMethods.ImportProfile,
            new ManagerImportProfileRequest(displayName, wgQuickConfiguration),
            managerCancellation.Token);
        var profile = WireGuardConfigParser.Parse(wgQuickConfiguration, result.Profile.Name);
        var item = new ProfileNavigationItem(
            profile,
            result.Profile.Name,
            result.Profile.DisplayName,
            result.Profile.State);
        var existing = Profiles.FirstOrDefault(value =>
            value.ManagerName?.Equals(result.Profile.Name, StringComparison.OrdinalIgnoreCase) == true);
        if (existing is not null)
        {
            Profiles.Remove(existing);
        }

        Profiles.Add(item);
        await RecordActivityAsync(
            WireRouteActivityKind.RouterOSProfileCreated,
            item,
            "Generated and imported a client profile from RouterOS.");
        ProfilesList.SelectedItem = item;
        return item;
    }

    private void UpdateRouterOSManagerAvailability()
    {
        var hasDiscovery = routerOSConnectedContext is not null;
        var hasInterfaces = routerOSInterfaces.Count > 0;
        var canImport = true;
        RouterOSSetUpPeerButton.IsEnabled = hasDiscovery
            && hasInterfaces
            && !isRouterOSBusy
            && canImport;
        RouterOSPeerActionHelpText.Text = !hasDiscovery
            ? "Connect to this router to enable peer setup."
            : !hasInterfaces
                ? "No WireGuard interfaces were found on this router."
                : string.Empty;
        RouterOSPeerActionHelpText.Visibility = RouterOSSetUpPeerButton.IsEnabled
            ? Visibility.Collapsed
            : Visibility.Visible;
        UpdateRouterOSRecoveryAction();
    }

    private async void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        StopActivityMonitoring();
        try
        {
            await EndAllConnectionRecordingsAsync();
        }
        catch (WireRouteStorageException)
        {
            // Shutdown must continue if optional local history cannot be finalized.
        }
        StopOnDemandMonitoring();
        trayIcon.Dispose();
        managerCancellation.Cancel();
        if (managerClient is not null)
        {
            await managerClient.DisposeAsync();
        }

        await localTunnelController.DisposeAsync();
        managerCancellation.Dispose();
    }
}
