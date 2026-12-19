# Local hosting guide: server, Windows clients, Android clients

This guide is for the person installing Quantity Tracker on the plant LAN. No internet connection is needed to run it.
It assumes Windows 10/11 or Windows Server 2019+ on the server PC.

## 1. Plan the network (before installing)

| Item | Recommendation |
|---|---|
| Server PC | A PC that stays on: wired Ethernet, UPS, sleep disabled (`powercfg /change standby-timeout-ac 0`), Windows Update active hours outside shifts. 4 cores and 8 GB RAM is ample for 50 operators. Use an SSD. |
| Stable address | Give the server a **DHCP reservation** (or a static IP), e.g. `192.168.10.5`. If you have local DNS, also add a name such as `qt-server.plant.local`. Operators will bookmark this address. |
| Wi-Fi | Operator devices must be on the **same LAN/VLAN** as the server, or a routed subnet in `AllowedNetworks`. Guest Wi-Fi with client isolation will **not** work. Check coverage where operators stand. |
| Network profile | The server's network must be **Private** or **Domain** in Windows. The firewall rule is not active on **Public** networks. |
| Port | `5443/TCP`, inbound to the server only. Nothing else is opened. The database is a local file. |

## 2. Install the server (Windows)

On a build PC with the .NET 10 SDK, run:

```powershell
./build/publish.ps1 -Server          # tests + publishes artifacts\publish\server-win-x64 (self-contained, includes deploy\ scripts)
```

Copy `artifacts\publish\server-win-x64` to the server PC, open **PowerShell as Administrator** in that folder, and run:

```powershell
cd deploy

# 1. Certificates: once (the CA lasts 10 years). Use every name/IP operators may type.
$ca  = Read-Host -AsSecureString 'Password for the CA key file (keep it safe)'
$pfx = Read-Host -AsSecureString 'Password for server.pfx'
.\New-ServerCertificate.ps1 -HostNames qt-server, qt-server.plant.local -IpAddresses 192.168.10.5 -CaPassword $ca -ServerPfxPassword $pfx

# 2. Service, firewall, first administrator
.\Install-Server.ps1 -PublishDir .. -PfxPath .\certs\server.pfx -PfxPassword $pfx -AdminUser supervisor
```

What `Install-Server.ps1` does:

- Installs to `C:\Program Files\QuantityTracker Server`. Data goes to `C:\ProgramData\QuantityTracker\Server` (database, backups, logs, certificate).
- Creates the Windows service **QuantityTrackerServer**: start type Automatic, runs as `NT SERVICE\QuantityTrackerServer`, restarted automatically after a crash.
- Adds the firewall rule *Quantity Tracker Server (HTTPS 5443)*: inbound TCP 5443, local subnet, Private/Domain profiles.
- Asks for the first administrator's password, starts the service and waits until `/health/ready` reports OK.

**Move `certs\QuantityTracker-LAN-CA.pfx` to offline storage now** (for example a USB stick in a safe). Only `QuantityTracker-LAN-CA.crt` goes to devices.

Then open `https://qt-server:5443/admin/` on the server and sign in. Set up the shop floor:

1. **Rooms**: add each room (Room ID such as `R1`, and a name).
2. **Operators & PINs**: add each operator (Operator ID, name, room), then click **Issue PIN**. The PIN is shown **once**; hand it to the operator.
3. **Settings**: maximum quantity, session lifetime and stale time, lockout, PIN expiry, offline buffering.
4. **Admin users**: add Supervisor accounts for the people who only work the queue.

### Configuration reference (`appsettings.Production.json` in the install folder)

| Setting | Default | Meaning |
|---|---|---|
| `Urls` | `https://0.0.0.0:5443` | Listening address and port. |
| `Kestrel:Certificates:Default:Path/Password` | set by installer | Server certificate. The file is readable only by Administrators and the service. |
| `QuantityTracker:DataDirectory` | `%ProgramData%\QuantityTracker\Server` | Database, `Backups\`, `Logs\`. |
| `QuantityTracker:AllowedNetworks` | loopback, 10/8, 172.16/12, 192.168/16, link-local | Source networks allowed to connect at all. Narrow this to your plant subnet(s). |
| `QuantityTracker:LoginAttemptsPerMinutePerIp` | 30 | Per-device login rate limit. |
| `QuantityTracker:BackupIntervalHours` / `BackupRetentionCount` / `BackupDirectory` | 24 / 30 / `<data>\Backups` | Scheduled online backups. Point `BackupDirectory` at a second disk or NAS share the service account can write to. |
| `QuantityTracker:MaxBatchSize` / `MaxQueueDepth` | 64 / 5000 | Group-commit size and admission limit (more than this gets 503 "server busy", retryable). |

Restart the service after editing: `Restart-Service QuantityTrackerServer`. Restarting is safe at any time, because admitted entries are committed before it stops.

### Simulation / trial server

To try the server without touching production data:

```powershell
QuantityTracker.Server.exe --simulation --data-dir D:\QtTrial --urls https://0.0.0.0:5543
```

This creates a separate database with rooms R1–R3, 50 operators `001`–`050` (PIN `9` + 5-digit number, e.g. `900007`) and
the admin `admin` / `simulation-admin`, written to `SIMULATION-CREDENTIALS.txt`. Every page shows a purple SIMULATION banner.

## 3. Windows client PCs (operators or supervisors)

1. Copy `QuantityTracker-LAN-CA.crt` to the PC and double-click it. Choose **Install Certificate… → Local Machine →
   Place all certificates in the following store → Trusted Root Certification Authorities**. Alternatively, as an administrator:
   `Import-Certificate -FilePath QuantityTracker-LAN-CA.crt -CertStoreLocation Cert:\LocalMachine\Root`
2. Open `https://qt-server:5443/` (operators) or `https://qt-server:5443/admin/` (supervisors) in Edge or Chrome. The padlock must show no warning. Bookmark it.
3. **Desktop dashboard** (optional): in Quantity Control Center, open **Network**, enter `https://qt-server:5443/`, the admin user and password, then click **Connect**. Leave the thumbprint field empty when the CA is installed (recommended). The local USB-numpad pages keep working as before.
4. USB or Bluetooth numpads need no setup on PCs. Type the number, then press **Enter** or the numpad's **Enter**.

## 4. Android devices (phones and tablets)

1. **Install the CA certificate** (once per device):
   - Copy `QuantityTracker-LAN-CA.crt` to the device (USB, or e-mail to a work account).
   - **Settings → Security & privacy → More security settings → Encryption & credentials → Install a certificate → CA certificate**. Accept the warning and pick the file. The exact menu names vary by manufacturer; search Settings for "CA certificate".
   - Android requires a screen lock (PIN or pattern) to install certificates.
   - Chrome uses user-installed CA certificates. Some other browsers and in-app web views do not, so **use Chrome**.
2. Open `https://qt-server:5443/` in **Chrome** and check that there is no certificate warning. Then use **⋮ → Add to Home screen** for one-tap access.
3. Set **Screen timeout** to a long value or use Stay awake while charging, and turn off **Battery optimisation for Chrome**. Otherwise Android may suspend the page. That is harmless, since the session survives and the page reconnects, but it is slower to resume.
4. USB OTG numpad: plug it in with an OTG adapter (USB-C or micro-USB to USB-A). Tick **External keypad connected (hide the on-screen keyboard)** on the entry screen so the soft keyboard does not cover the screen. Then work through [ANDROID_OTG_CHECKLIST.md](ANDROID_OTG_CHECKLIST.md) once for every device model.
5. MDM or kiosk (optional): with Android Enterprise, lock the device to Chrome with the bookmark, and push the CA certificate through the MDM.

iOS and iPadOS: install the `.crt` profile, then enable it under *Settings → General → About → Certificate Trust Settings*. Use Safari or Chrome.

## 5. Health monitoring

| Check | How |
|---|---|
| Is it up? | `https://qt-server:5443/health/ready` returns `200` with `{"status":"ready","database":true,…}`. Returns `503` if the database is unavailable. Point any monitoring tool (PRTG, Zabbix, Uptime Kuma, Task Scheduler + PowerShell) at it every minute. |
| Live view | Admin console → **System**: health, queue depth, last FCFS sequence, latency p50/p95/p99. |
| Logs | `C:\ProgramData\QuantityTracker\Server\Logs\server-<date>.log` (daily; simulation: `server-simulation-<date>.log`). Service start/stop and crash restarts appear in the Windows *System* event log (Service Control Manager). |
| Service | `Get-Service QuantityTrackerServer`. Recovery actions restart it automatically. |
| Certificate expiry | The server certificate is valid for 397 days. Renew about a month early: `.\New-ServerCertificate.ps1 … -ExistingCaPfx <CA pfx>`, then rerun `Install-Server.ps1` with the new `server.pfx`. Devices do not need anything new, because the CA is unchanged. |

## 6. Backup and recovery

- **Automatic**: an online, consistent backup every 24 h to `C:\ProgramData\QuantityTracker\Server\Backups` (30 kept). **Copy that folder off the server** (to a NAS or nightly job): a backup on the same disk does not survive a disk failure.
- **On demand**: admin console → **System → Back up database now**.
- **Restore** (PowerShell as Administrator):

  ```powershell
  .\Restore-ServerDatabase.ps1 -BackupFile 'C:\ProgramData\QuantityTracker\Server\Backups\<file>.db'
  ```

  The service stops gracefully, the backup is swapped in at start-up, and the previous database is kept as `Backups\pre-restore_<time>.db`. FCFS numbering continues **after the highest number ever issued**. Entries made after the backup are not in the restored data, but remain in the pre-restore copy.

### Recovery playbook

| Symptom | Action |
|---|---|
| Operators see "Connection lost" | Check Wi-Fi and `…/health/ready` from the device. Their entries stay on the device marked *not yet accepted* and are sent automatically. Do **not** ask them to retype. |
| Server PC rebooted or crashed | Nothing to do: the service starts automatically, and devices reconnect and resume their sessions. Every confirmed entry (with a #number) is safe. |
| Operator: "already logged in on another device" | Admin console → **Sessions** (or Operators) → **Release** / **Force logout**, then the operator logs in on the new device. |
| Operator locked out or forgot PIN | **Operators & PINs → Unlock** or **Reset PIN** (the old PIN stops working immediately). |
| Certificate warning on devices | The device lacks the CA (§3/§4), the address is not in the certificate (re-issue with that name or IP), or the certificate expired (§5). |
| Database damaged or disk replaced | Reinstall (`Install-Server.ps1`), then `Restore-ServerDatabase.ps1` with the newest off-server backup. |
| Lost all admin passwords | On the server, as Administrator, in the install folder: `QuantityTracker.Server.exe reset-admin-password <user>` (the service may stay running). |
