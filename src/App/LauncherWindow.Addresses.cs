using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading.Tasks;
using System.Windows.Forms;
using Annex.Core;
using Annex.Hud;

namespace Annex.App
{
    sealed partial class LauncherWindow
    {
        readonly Timer addressTimer = new Timer { Interval = 30000 };
        readonly List<ClientAddress> candidates = new List<ClientAddress> { ClientAddress.Computer };
        ClientAddress selectedAddress = ClientAddress.Computer;
        string addressKey, customHost, singBoxUrl, discoveryError;
        bool watchingNetwork, refreshing, haveSnapshot;
        bool ResolvingAddress => refreshing && !haveSnapshot &&
            !(selectedAddress.Key == addressKey && (addressKey == "computer" || addressKey == "custom"));
        long lastDiscovery = -30000;
        public event Action<ClientAddress> AddressSelected;

        public void SetAddressConfig(Config config)
        {
            if (!watchingNetwork) {
                watchingNetwork = true;
                NetworkChange.NetworkAddressChanged += NetworkChanged;
                addressTimer.Tick += delegate {
                    if (activePopover == ActivePopover.Stream) RefreshAddresses();
                    else addressTimer.Stop();
                };
            }
            addressKey = config.AddressKey;
            customHost = config.CustomHost;
            if (singBoxUrl != config.SingBoxUrl) {
                singBoxUrl = config.SingBoxUrl;
                lastDiscovery = -30000;
                candidates.RemoveAll(a => a.Key.StartsWith("sing-box:", StringComparison.Ordinal));
                if (activePopover == ActivePopover.Stream) RefreshAddresses();
            }
            ApplyAddress();
        }

        void StopAddressRefresh()
        {
            if (watchingNetwork) NetworkChange.NetworkAddressChanged -= NetworkChanged;
            addressTimer.Dispose();
        }

        void NetworkChanged(object sender, EventArgs args)
        {
            if (!IsHandleCreated) return;
            try {
                BeginInvoke(new Action(() => {
                    if (IsDisposed) return;
                    lastDiscovery = -30000;
                    if (activePopover == ActivePopover.Stream) RefreshAddresses();
                }));
            } catch (InvalidOperationException) { } // Handle destroyed during shutdown.
        }

        static Task<(ClientAddress[] Items, string Error)> Query(string source, Func<IEnumerable<ClientAddress>> read) =>
            Task.Run(() => {
                try { return (read().ToArray(), (string)null); }
                catch (Exception ex) {
                    System.Diagnostics.Trace.WriteLine(source + ": " + ex.Message);
                    return (Array.Empty<ClientAddress>(), source + " unavailable");
                }
            });

        async void RefreshAddresses()
        {
            if (watchingNetwork) addressTimer.Start();
            if (refreshing || hudClock.ElapsedMilliseconds - lastDiscovery < 30000) return;
            refreshing = true;
            lastDiscovery = hudClock.ElapsedMilliseconds;
            if (ResolvingAddress) SetHost(host);
            string url = singBoxUrl;
            var results = await Task.WhenAll(Query("LAN", ClientAddress.Lan), Query("Tailscale", ClientAddress.Tailscale),
                Query("sing-box", () => SingBoxAddresses.Read(url)));
            refreshing = false;
            if (IsDisposed || Disposing) return;
            if (lastDiscovery < 0) { RefreshAddresses(); return; }
            haveSnapshot = true;
            candidates.Clear();
            candidates.AddRange(results.SelectMany(r => r.Items));
            candidates.Add(ClientAddress.Computer);
            discoveryError = results.FirstOrDefault(r => r.Error != null).Error;
            ApplyAddress();
        }

        void ApplyAddress()
        {
            candidates.RemoveAll(a => a.Key == "custom");
            if (ClientAddress.ValidHost(customHost)) candidates.Add(new ClientAddress("custom", "Custom", customHost));
            selectedAddress = candidates.Find(a => a.Key == addressKey) ?? candidates[0];
            SetHost(host);
            if (dropdownOwner == DropdownOwner.Address && floatingDropdown.IsOpen) ShowAddressMenu();
        }

        void ChooseAddress(ClientAddress choice)
        {
            CloseDropdown();
            try { AddressSelected?.Invoke(choice); }
            catch (Exception ex) { ShowToast(ToastKind.Error, ex.Message); return; }
            addressKey = choice.Key;
            if (addressKey == "custom") customHost = choice.Host;
            ApplyAddress();
        }

        void ToggleAddressMenu()
        {
            if (dropdownOwner == DropdownOwner.Address && floatingDropdown.IsOpen) { CloseDropdown(); return; }
            CloseDropdown();
            ShowAddressMenu();
        }

        void ShowAddressMenu()
        {
            var items = new List<DropdownEntry>();
            if (ResolvingAddress) items.Add(new DropdownEntry { Label = "Finding addresses...", Enabled = false });
            foreach (var choice in candidates) {
                items.Add(new DropdownEntry {
                    Label = choice.Host, Meta = choice.Label, Checked = !ResolvingAddress && choice == selectedAddress,
                    OnClick = () => ChooseAddress(choice)
                });
            }
            if (discoveryError != null) items.Add(new DropdownEntry { Label = discoveryError, Enabled = false });
            items.Add(new DropdownEntry {
                Label = "Custom address...", SeparatorBefore = true, OnClick = () => {
                    ClosePopovers();
                    string input = AnnexDialog.PromptAddress(this, customHost, ClientAddress.ValidHost);
                    if (input != null) ChooseAddress(new ClientAddress("custom", "Custom", input));
                }
            });
            dropdownOwner = DropdownOwner.Address;
            floatingDropdown.Open(items, streamPopover.AddressBoundsScreen(), false, 258f, Theme.Scale(this));
        }
    }
}
