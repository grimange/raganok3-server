# Direct LAN access to the administration panel

This deployment runs nginx under the same user systemd manager as `ro3emu.service`. It binds one private IPv4 address on TCP 5381. Only listed source addresses can open the panel. An approved browser that opens the HTTP address receives a redirect to HTTPS. The application still checks the account, staff role and configured two-factor policy. The game process serves the panel on loopback and trusts forwarding headers from the local proxy.

## Install

Use a fixed LAN address for the server and reserve an address for each approved device. Keep the router free of public port forwards for 5381. The host firewall must permit authorized LAN connections. On a host with an enforced firewall, scope any allow rule to the LAN interface, destination address and approved source addresses.

The commands below assume nginx is installed at `/usr/sbin/nginx`, the game has an existing user service named `ro3emu.service`, and its operator has enabled user lingering. Run them as the game service user from this directory.

1. Set `PANEL_IP` to the server's LAN IPv4 address and `DEVICE_IP` to the first approved client's reserved IPv4 address. Create a private deployment directory and render the configuration.

   ```sh
   umask 077
   panel_dir="$HOME/ro3emu/panel-lan"
   unit_dir="$HOME/.config/systemd/user"
   install -d -m 700 "$panel_dir" "$unit_dir/ro3emu.service.d"
   sed "s/@PANEL_IP@/${PANEL_IP:?}/g" nginx.conf.in > "$panel_dir/nginx.conf"
   printf '%s/32 1;\n' "${DEVICE_IP:?}" > "$panel_dir/devices.conf"
   sed "s/@PANEL_IP@/$PANEL_IP/g" panel.conf.in > "$unit_dir/ro3emu.service.d/50-panel-lan.conf"
   install -m 644 ro3emu-panel.service "$unit_dir/"
   ```

2. Generate the TLS key and signing request on the server. Have a CA trusted by the approved devices sign a server certificate for the IP address. Return the certificate and any necessary intermediate chain as `panel.crt`. Keep the private key on the server and the CA signing key with its issuer.

   ```sh
   openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:P-256 -noenc \
     -keyout "$panel_dir/panel.key" -out "$panel_dir/panel.csr" \
     -subj "/CN=$PANEL_IP" -addext "subjectAltName=IP:$PANEL_IP"
   ```

3. After the certificate is installed, test the configuration and restart the game during an idle window. Restarting the game ends in-memory sessions. Enabling the proxy links it to the game service so both start at boot, and stop or restart together.

   ```sh
   /usr/sbin/nginx -t -p "$panel_dir/" -c nginx.conf
   systemctl --user daemon-reload
   systemctl --user enable ro3emu-panel.service
   systemctl --user restart ro3emu.service
   systemctl --user is-active ro3emu.service ro3emu-panel.service
   ```

## Operate

- Open `https://<server LAN IP>:5381/` directly on an approved device. Configure each new device to trust the issuer through a trusted distribution channel. The game announces the HTTPS URL at `/ro3emu/panel` on its HTTP port.
- To approve another device, add one line of the form `<reserved device IPv4>/32 1;` to `~/ro3emu/panel-lan/devices.conf`. Remove its line to revoke access. Run `systemctl --user reload ro3emu-panel` to check and apply the file. An empty file denies every LAN device. For immediate revocation of an active session, restart the proxy to close its connections.
- Check both units with `systemctl --user status ro3emu ro3emu-panel`. Inspect proxy errors with `journalctl --user -u ro3emu-panel`. Check the certificate expiry with `openssl x509 -in ~/ro3emu/panel-lan/panel.crt -noout -enddate`. Renew with the trusted issuer before expiry, verify the IP and chain, replace the certificate and reload the proxy.
- From an approved device, HTTPS should load the panel with a trusted certificate, and a signed-out GET of `/api/admin/server` should return 401. An unlisted source should receive no panel response over either HTTP or HTTPS.
- Back up the private proxy directory and user unit files alongside the existing game configuration. The device list, private keys and runtime files belong outside the source checkout.
- To return to loopback-only access, run `systemctl --user disable --now ro3emu-panel`, move `50-panel-lan.conf` out of the game's drop-in directory, run `systemctl --user daemon-reload`, and restart the game during an idle window. Confirm that only loopback listens on 5381.
