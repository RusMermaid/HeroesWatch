# VPS deployment

The application runs as `heroeswatch.service` on the existing Ubuntu server. `systemd` starts it at boot and restarts it after a failure. It runs as an unprivileged dynamic user and listens only on `127.0.0.1:5080`.

Published files are stored under `/opt/heroeswatch/releases/`; `/opt/heroeswatch/current` selects the active release. The service unit is `/etc/systemd/system/heroeswatch.service` and the nginx site is `/etc/nginx/sites-available/heroeswatch`.

## Member accounts

The Production website requires the PostgreSQL member provider, a protected connection file and the dedicated runtime role. The [member database runbook](members/README.md) covers provisioning, verified cutover and the explicit SQLite emergency rollback selector.

The normal PostgreSQL service stores member records in `heroeswatch_members`. The website's private state directory holds its Data Protection keys and short-lived handoffs. Retained SQLite sources and rollback exports belong in protected recovery storage. The runbook includes backup and integrity checks for each store.

The unit reads the optional root-owned file `/etc/heroeswatch/accounts.env` (mode `0600`). Supply systemd environment assignments there, then restart `heroeswatch.service` to apply changes. Provider consoles can use `https://heroeswatch.net/privacy` for the public account privacy page.

| Sign-in method | Private environment settings | Provider configuration |
| --- | --- | --- |
| Google | `Authentication__Google__ClientId`, `Authentication__Google__ClientSecret` | Register a web client with the exact redirect URI `https://heroeswatch.net/signin-google`. The app requests `openid` and `email`. |
| Yandex ID | `Authentication__Yandex__ClientId`, `Authentication__Yandex__ClientSecret` | Register the exact redirect URI `https://heroeswatch.net/signin-yandex` and grant the email permission `login:email`. |
| Email code | `Accounts__Mail__Host`, `Accounts__Mail__Port`, `Accounts__Mail__FromAddress`, `Accounts__Mail__Username`, `Accounts__Mail__Password` | Use an authenticated SMTP relay with STARTTLS on port `587` and a sender address authorised by the relay. Email delivery also supports mailbox checks when linking a new provider identity. |

Set optional `Accounts__Mail__DailyCodeLimit` to the number of sign-in and account-link codes the site can attempt per rolling day (10 to 5760). Use the mail allowance after reserving headroom for account security notices and any other traffic using the same relay. The site counts five-minute aggregate buckets without addresses. It reserves at least 25% of the daily limit for previously verified browsers and signed-in verification, including at least 10% reserved for signed-in verification alone. The oldest partial bucket counts in full. The setting starts tracking daily use when enabled. Earlier messages still count against the relay’s own allowance.

### Mail delivery and DMARC reporting

Incoming mail for `heroeswatch.net` goes to Spacemail. The mailbox for aggregate DMARC reports is `dmarc@heroeswatch.net`. The website sends sign-in codes and account security notices through Resend using `accounts.heroeswatch.net`. The reporting mailbox and the website SMTP relay have separate credentials.

In Spaceship Advanced DNS for `heroeswatch.net`, add one TXT record at `_dmarc` and one at `_dmarc.accounts`. Use this value for both during monitoring.

```text
v=DMARC1; p=none; rua=mailto:dmarc@heroeswatch.net
```

Check each hostname on every authoritative nameserver after saving the records.

```sh
for server in $(dig +short NS heroeswatch.net); do
    for host in _dmarc.heroeswatch.net _dmarc.accounts.heroeswatch.net; do
        dig @"$server" "$host" TXT +norecurse +noall +comments +answer
    done
done
```

Each answer should contain one DMARC policy pointing to the reporting mailbox. Before enabling enforcement, review the aggregate reports and a receiving mailbox’s `Authentication-Results` for mail from each service. A DMARC pass requires either a passing DKIM signing domain or a passing SPF envelope domain aligned with the visible From domain.

### Import an approved Heroes Community roster

Use entries supplied or approved by Heroes Community moderators with each member's consent to automatic profile linking. The input is a UTF-8 JSON array such as `[{"email":"member@example.invalid","handle":"ExampleMember"}]`. Each row accepts exactly these two strings. The importer supports up to 4 MiB and 20,000 entries per run.

Run the following from a root shell on the VPS. Set `member_migrator_connection_file` to the protected absolute path for the member migrator connection and replace the input path with the approved roster. The transient operator service uses its own OS identity and private runtime directory. It copies the systemd credential to mode `0600` and reads the roster from stdin.

```sh
systemd-run --quiet --wait --pipe --collect --expand-environment=no \
  --property=User=heroeswatch-members-operator --property=DynamicUser=yes \
  --property=RuntimeDirectory=heroeswatch-member-operator-%N --property=RuntimeDirectoryMode=0700 \
  --property=UMask=0077 --property=WorkingDirectory=/opt/heroeswatch/current \
  --property=SupplementaryGroups=heroeswatch-members-db \
  --property="LoadCredential=members-operator.connection:$member_migrator_connection_file" \
  --setenv=Accounts__Provider=PostgreSQL \
  /bin/sh -ec 'export Accounts__DataDirectory="$RUNTIME_DIRECTORY/state"
               export Accounts__PostgreSqlConnectionFile="$RUNTIME_DIRECTORY/members-operator.connection"
               /usr/bin/install -m 0600 "$CREDENTIALS_DIRECTORY/members-operator.connection" "$Accounts__PostgreSqlConnectionFile"
               exec /usr/bin/dotnet HeroesWatch.Web.dll accounts import-community --input -' \
  < /absolute/path/to/approved.json
```

The command prints the count of new entries. Importing the same roster again adds zero. A conflicting or invalid entry rejects the batch. The import links matching existing members immediately. An approved entry imported before signup links when the member creates an account with the matching verified address. Matching preserves the case of the mailbox local part and normalises the domain.

An upgrade preserves previously claimed links. An ordinary repeat import leaves a legacy unclaimed invitation in the manual workflow. After obtaining the member's fresh opt-in to automatic linking, re-import the original email and handle using `accounts import-community --input - --confirm-legacy-consent` in the command above. Supply only entries covered by that consent. Reconfirmed entries add zero to the new-row count.

For a member without a local nickname, the store uses the approved forum handle if it is valid and available. A nickname conflict still allows the verified forum link. The member can choose an available local nickname on `/account`. Nickname edits and private forum shortcuts affect only the Heroes Watch account store.

### Existing Heroes Watch quality-point ledger

The local moderator ledger uses verified member email to find an existing account. Its event identifiers make retries safe. Supply a private UTF-8 JSON array, for example:

```json
[{"eventId":"map-contest-2026-award-14","email":"member@example.invalid","points":1,"reason":"Reviewed the winning map"}]
```

Use the same service identity and stdin invocation shown above, replacing `accounts import-community --input -` with `accounts award-reputation --input -`. A signed nonzero number records an award or deduction. Repeating an identical event adds no points. The existing ledger is retained. News Reputation has its own release-zero value.

Member status is assigned by an operator using the immutable `members.id`. The `member_statuses` table stores Member, Founder, CoFounder or Moderator. A member without a status row displays Member. Keep the badge recipient’s immutable ID (32 lowercase hexadecimal characters) in `Reputation__FounderMemberId`. This independent setting displays the honorary 7 and five purple stars. Both features concern profile presentation. Authentication and permissions use their existing rules.

## Existing shared services

Xray already owns public port 443 for VPN traffic. Do not replace that listener or its client configuration. The website HTTPS path is domain SNI -> Xray TLS -> nginx on `127.0.0.1:18081` -> ASP.NET Core on `127.0.0.1:5080`. The existing IP certificate stays first and the existing download fallback stays on port 18080.

Nginx serves HTTP-01 certificate challenges from `/var/lib/heroeswatch-acme` on public port 80. The existing acme.sh IP-certificate renewal uses this webroot. Preserve its short-lived certificate profile, renewal schedule and reload hook.

## Verify and maintain

```sh
systemctl status heroeswatch
journalctl -u heroeswatch --since today
curl --fail http://127.0.0.1:5080/healthz
nginx -t
```

Publish a new portable Release build, copy it into a new release directory, update the `current` symlink, and restart only `heroeswatch.service`. For application rollback, point `current` at the previous release and restart the service. Verify loopback health, the private PostgreSQL socket, the runtime database role and a public profile that reads the member database. [Member service recovery checks](members/README.md#verify-member-service-recovery)

The first-install server backup is `/root/heroeswatch-setup/backups/20261101-initial`. It contains a consistent VPN database backup and the original certificate/service configuration. Keep backups and credentials on the server; do not copy them into this repository.

The website's dedicated access and failure logs record normalized paths, status and timing. Query strings and referrers are omitted. Install `nginx-logrotate.conf` under `/etc/logrotate.d/heroeswatch` with root ownership. Create `/var/log/nginx/heroeswatch` as `root:www-data` with mode `0750`, and initialize its `access.log` and `failures.log` as `www-data:adm` with mode `0640`. Rotation retains seven daily files. The Ubuntu Nginx build keeps critical diagnostics in a bounded memory buffer. Protected crash captures can still contain in-flight requests.

The apex and www HTTPS hosts send one-day HSTS. All website responses include SAMEORIGIN framing protection. Check the browser console for the report-only content security policy when changing media or sign-in integrations.

## Shared VPS reboot

Arrange a maintenance window with the owner. A host restart briefly interrupts the website, SSH and VPN. Before the window, verify recent protected backups, the recovery console, the selected GRUB entry and its matching kernel and initramfs. Record the running kernel, website health and VPN service state.

After restarting, reconnect with strict SSH host-key checking. Verify the running kernel, `heroeswatch.service`, `x-ui.service`, the public HTTPS health endpoint and a normal HTTPS request through an existing VPN client. Keep the remote IDE unit in its prior enabled or disabled state. Run the database cutover in its own window so its rollback boundary is clear.

## Rider remote development

The full Git checkout is `/srv/heroeswatch/source`, owned by the restricted `heroesdev` account. Rider connects through SSH port 22022 and opens `/srv/heroeswatch/source/src/web/HeroesWatch.sln`. Git origin is the existing HeroesWatch GitHub repository; the live baseline is on `main`; use feature branches for further work. Normal Commit, Push and Pull actions synchronize source. IDE preferences synchronization is separate.

`heroeswatch-ide.service` points to the patched Rider 2025.3.5.3 backend. The VPS keeps this unit disabled between remote development sessions. The local Rider/Gateway launcher opens its thin client. Keep Gateway running while connected. The backend has a 3 GiB RAM limit and up to 3 GiB swap; a 4 GiB swap file is available on the VPS. The Java heap is configured separately at 1 GiB in the development account. These settings were added after the initial IDE startup exceeded its earlier memory cap.

The website service is independent of the IDE. Development previews use port 5081; production uses port 5080. No extra public IDE port is opened.

```sh
systemctl status heroeswatch-ide
journalctl -u heroeswatch-ide --since today
```
