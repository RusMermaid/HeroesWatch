# Update recovery on the shared VPS

Ubuntu's unattended upgrades, website release activation and the VPN panel have separate lifecycles. Keep the production services boot-enabled and the named member PostgreSQL cluster on its package-managed startup policy. [Member service recovery](../members/README.md#verify-member-service-recovery)

## Install the recovery policy

Use a reviewed checkout on the Ubuntu 24.04 VPS. Run the following as root from the repository root between maintenance operations. Keep earlier local overrides in place.

```sh
files=src/web/deploy/recovery
install -D -o root -g root -m 0755 "$files/update-recovery" /usr/local/libexec/heroeswatch-update-recovery
install -D -o root -g root -m 0755 "$files/activate-release" /usr/local/sbin/heroeswatch-activate-release

for unit in heroeswatch heroes-mobileconfig x-ui; do
    install -D -o root -g root -m 0644 "$files/restart-always.conf" "/etc/systemd/system/$unit.service.d/90-heroeswatch-recovery.conf"
done
for unit in nginx postgresql@16-heroeswatch_members; do
    install -D -o root -g root -m 0644 "$files/restart-on-failure.conf" "/etc/systemd/system/$unit.service.d/90-heroeswatch-recovery.conf"
done
install -D -o root -g root -m 0644 "$files/apt-daily-upgrade.conf" /etc/systemd/system/apt-daily-upgrade.service.d/90-heroeswatch-recovery.conf
install -D -o root -g root -m 0644 "$files/website-release-condition.conf" /etc/systemd/system/heroeswatch.service.d/91-heroeswatch-release-condition.conf
for unit in heroeswatch-activate-release@.service heroeswatch-restore-release.service heroeswatch-reconcile-release.service; do
    install -o root -g root -m 0644 "$files/$unit" "/etc/systemd/system/$unit"
done
systemctl daemon-reload
systemctl enable --now heroeswatch-restore-release.service
```

The ASP.NET site, the mobile configuration download service and 3x-ui restart on unexpected exits. Nginx and the named PostgreSQL service restart on failures. Retry delays grow from three to thirty seconds. A deliberate `systemctl stop` still takes effect. 3x-ui supervises its Xray child, which serves both the VPN and public website TLS.

## After an unattended Ubuntu update

The `apt-daily-upgrade.service` pre-hook records which production units were active and enabled. Its post-hook runs on successful and failed transactions. It can start eligible services left down by the update, ordered so the website can follow its member database. It checks the private PostgreSQL socket, the site directly and through nginx and Xray, the public member route, the configuration download and the VPN TLS listener. The probes use local connections and the system certificate trust store. Read the recovery result in the system journal.

```sh
journalctl -u apt-daily-upgrade.service --since today --grep=heroeswatch-update-recovery
systemctl --failed
```

The hooks use the existing Ubuntu update schedule. A failed availability check is recorded in the journal. For planned service work overlapping an upgrade, create `/run/heroeswatch-maintenance.pause` as root before stopping services and remove it after bringing them back. The member cutover's existing `/run/heroeswatch-member-maintenance` marker also excludes the site and its database from this hook. Ubuntu package scripts can issue their own start commands. Schedule work that requires those services to stay down outside the active package transaction. For VPN binary upgrades, use the separately reviewed release, private panel backup and restore procedure.

## Activate a reviewed website release

Publish the approved ASP.NET commit into its own root-controlled `/opt/heroeswatch/releases/<first-12-hex-digits>` directory. Use the full, lowercase, 40-character commit in the command. The helper checks the embedded .NET revision, the current release and its member-backed readiness before changing the live link. Use this path for application releases compatible with the current database. Schema changes follow the [database cutover procedure](../members/README.md#cut-over-with-writes-paused).

```sh
release_commit=$(git rev-parse --verify 'HEAD^{commit}')
systemctl start "heroeswatch-activate-release@${release_commit}.service"
journalctl -u "heroeswatch-activate-release@${release_commit}.service" -n 20 --no-pager
```

Systemd owns the activation even if the operator's SSH connection closes. When the new application fails its local startup or member-readiness checks, the helper selects the previous release, restarts the website and checks it again. An nginx-only failure is reported separately so a working application keeps serving. The member database, Data Protection keys and VPN state stay outside the application release directories.

A protected pending record lets the service restore the prior release after an interrupted activation. If Ubuntu is already updating when rollback begins, systemd can finish reconciling the serving process after the package transaction ends. At boot the restore service runs before the website. If the guard finds an unresolved release at boot, it blocks website startup until it recovers the previous release. If recovery fails, inspect the restore service's journal, repair the previous release and run `systemctl restart heroeswatch-restore-release.service`, then `systemctl start heroeswatch.service`. Keep both release directories until recovery is verified.
