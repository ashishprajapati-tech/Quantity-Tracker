# Release and deployment instructions

## 1. Build a release

On a build PC with the .NET 10 SDK (and Microsoft Edge, for the browser tests):

1. Set the version in `Directory.Build.props` (`<Version>`).
2. Run the tests:

   ```powershell
   dotnet build QuantityTracker.slnx -c Release
   dotnet test tests/QuantityTracker.Tests -c Release           # desktop / USB numpad (65 tests)
   dotnet test tests/QuantityTracker.Server.Tests -c Release    # server, FCFS, sessions, security, restart, migration (59 tests)
   dotnet test tests/QuantityTracker.BrowserTests -c Release    # real Edge against the real server process (5 tests)
   ```

3. Publish:

   ```powershell
   ./build/publish.ps1 -Server             # desktop -> artifacts\publish\win-x64, server -> artifacts\publish\server-win-x64
   ./build/publish.ps1 -Server -Installer  # also the desktop installer (Inno Setup 6)
   ```

`publish.ps1 -Server` runs the desktop and server test suites before publishing, and checks that the server output contains the
operator page, the admin console and the SignalR client. The browser tests are separate because they need Edge.

Release artifacts:

| Artifact | For |
|---|---|
| `artifacts\publish\server-win-x64\` (with `deploy\`) | The plant server PC: self-contained, so no .NET install is needed. |
| `artifacts\installer\QuantityTracker-Setup-<ver>-x64.exe` or `artifacts\publish\win-x64\` | Supervisor PCs that use the desktop app (local USB numpads and/or the Network page). |
| `QuantityTracker-LAN-CA.crt` (created once at first install) | Every operator device and admin PC. |

Sign the executables (`signtool`) if your policy requires it; they are unsigned by default.

## 2. First deployment

Follow [HOSTING_GUIDE.md](HOSTING_GUIDE.md) §1–§4:

1. Plan the network.
2. Create the certificates.
3. Run `Install-Server.ps1`.
4. Create rooms, operators and PINs, and supervisors.
5. Install the CA on the devices.
6. Run [ANDROID_OTG_CHECKLIST.md](ANDROID_OTG_CHECKLIST.md) per device model.
7. Run the load tool once on the server ([PERFORMANCE_REPORT.md](PERFORMANCE_REPORT.md)).

**Go-live check (15 minutes):**

- [ ] `https://<server>:5443/health/ready` returns `ready` from a phone on the shop-floor Wi-Fi.
- [ ] Two operators submit, and the admin console shows both in order. Click **Accept** on one; history and CSV show it as Accepted. (Create and start a trade first: entries are refused while none is running.)
- [ ] A second device for the same operator is refused with the exact message. **Force logout** releases it.
- [ ] Reboot the server PC. The service comes back without anyone logging in, and the devices resume without logging in again.
- [ ] Back up now (System tab), then copy the `Backups` folder to its off-server location.

## 3. Upgrading an existing installation

Production data is preserved. Database migrations run automatically at start-up and only add tables and columns. The
`NetworkMultiOperator` migration keeps every existing submission and gives it an FCFS number equal to its old serial number.

1. Choose a quiet moment. Operators' pending entries survive the restart, so a shift does not need to stop.
2. Copy the new `server-win-x64` folder to the server and run, as Administrator:

   ```powershell
   cd <new folder>\deploy
   $pfx = Read-Host -AsSecureString 'server.pfx password'
   .\Install-Server.ps1 -PublishDir .. -PfxPath C:\ProgramData\QuantityTracker\Server\certs\server.pfx -PfxPassword $pfx
   ```

   This stops the service gracefully (admitted entries are committed first) and copies the database to
   `Backups\pre-upgrade_<time>.db`. It then replaces the program files (the configuration file is kept) and starts the service, which migrates the database.
   When asked for the administrator password, leave it empty if the account already exists.
3. Verify `/health/ready` and the admin console. Operators' pages reconnect by themselves.

**Desktop app**: run the new installer on each supervisor PC. The local database is migrated on first start.

### Rollback

1. `Stop-Service QuantityTrackerServer`
2. Reinstall the previous `server-win-x64` folder with `Install-Server.ps1`.
3. If the new version applied a migration the old version does not know, restore the pre-upgrade copy:
   `.\Restore-ServerDatabase.ps1 -BackupFile C:\ProgramData\QuantityTracker\Server\Backups\pre-upgrade_<time>.db`.
   Entries committed after the upgrade then remain only in the newer database, which is kept as `pre-restore_*.db`. Export them first (History → CSV) if needed.

## 4. Configuration changes without a release

| Change | Where | Restart needed? |
|---|---|---|
| Max quantity, session times, heartbeat, lockout, PIN expiry and length, offline buffering | Admin console → Settings | No (operators pick up policy at their next login or page load) |
| Rooms, operators, PINs, admin users | Admin console | No |
| Port, allowed networks, backup schedule and location, certificate | `appsettings.Production.json` / `Install-Server.ps1` | Yes: `Restart-Service QuantityTrackerServer` |

## 5. Data migrations: developer notes

```powershell
dotnet tool restore
dotnet ef migrations add <Name> -p src/QuantityTracker.Infrastructure -s src/QuantityTracker.Infrastructure -o Data/Migrations
```

Rules that keep upgrades safe:

- Only additive changes in a single release (expand/contract).
- Backfill new NOT NULL columns in the migration.
- Never renumber `FcfsSequence`, and never lower `SequenceCounters`.
- Add a test along the lines of `MigrationTests` (create the old schema, insert rows, migrate, and assert nothing changed).
