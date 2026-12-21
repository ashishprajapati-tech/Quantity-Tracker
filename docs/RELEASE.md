# Release and deployment instructions

## 1. Build a release

On a build PC with the .NET 10 SDK:

1. Set the version in `Directory.Build.props` (`<Version>`).
2. Run the tests:

   ```powershell
   dotnet build QuantityTracker.slnx -c Release
   dotnet test tests/QuantityTracker.Tests -c Release
   ```

3. Publish:

   ```powershell
   ./build/publish.ps1             # tests, then self-contained desktop app -> artifacts\publish\win-x64
   ./build/publish.ps1 -Installer  # also the installer (Inno Setup 6) -> artifacts\installer\QuantityTracker-Setup-<ver>-x64.exe
   ```

Sign the executable and installer (`signtool`) if your policy requires it; they are unsigned by default.

## 2. First deployment

1. Run the installer on the station PC (or copy `artifacts\publish\win-x64` and run `QuantityTracker.exe`).
2. Register the operators and numpads (README §4).
3. Set **Settings → Trade naming** and the backup folder.
4. Run [HARDWARE_TEST_PLAN.md](HARDWARE_TEST_PLAN.md) with the real hubs and numpads.

**Go-live check (10 minutes):**

- [ ] Every numpad shows **Connected** in Device Monitor.
- [ ] Two operators type a quantity. The Live trade screen shows both in the queue and in the operator totals.
- [ ] Press **Submit**. A new trade opens with the next name. The Trade report shows the submitted trade with its submit
      time (to the microsecond) and your Windows user. History shows the entries as Accepted.
- [ ] Settings → **Back up now**, then copy the `Backups` folder off the PC.

## 3. Upgrading an existing installation

1. Take a backup: Settings → **Back up now**.
2. Run the new installer. The database is migrated automatically on first start.

### Upgrading from 1.1 (named trades) to 1.2 (always-open trade)

The `TradeFlowRedesign` migration changes the trades table. It keeps every entry. It also:

- drops the network-mode tables (rooms, PIN credentials, sessions, admin users, login attempts) and the network columns of
  entries and operators;
- turns the **Running** trade into the open trade and every **Closed** trade into a submitted trade. The close time and
  user become the submit time and user;
- deletes **Draft** trades without entries and removes the trade custom fields.

Entries still **Pending** in an old closed trade stay Pending; they remain visible in History. Version 1.1 cannot open
the upgraded database. To go back, restore the backup taken before the upgrade.

### Rollback

1. Uninstall the new version (the database is kept) and install the previous one.
2. If the new version migrated the database, restore the backup taken before the upgrade: Settings → **Restore**.
   Entries recorded after the upgrade are then only in the newer database, kept as `pre-restore_*.db`. Export them
   first (History → CSV) if needed.

## 4. Data migrations: developer notes

```powershell
dotnet tool restore
dotnet ef migrations add <Name> -p src/QuantityTracker.Infrastructure -s src/QuantityTracker.Infrastructure -o Data/Migrations
```

Rules that keep upgrades safe:

- Review every generated migration. EF Core can mistake a removed column plus an added one for a rename, which loses data.
- Backfill new NOT NULL columns in the migration.
- Never renumber `FcfsSequence`, and never lower `SequenceCounters`.
- Add a test like `MigrationTests`: migrate to the previous version, insert rows with SQL, migrate to the latest and check the data.
