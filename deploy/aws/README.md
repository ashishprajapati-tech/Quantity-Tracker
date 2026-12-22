# Quantity Control Center central server on AWS

**For:** the NewJaisa IT person who sets up and runs the central server for multi-site sync (QTC-CR-003, WP01).
**You need:** admin access to the AWS account, access to the DNS of newjaisa.com, a Google Workspace admin (for one
sign-in setting), and basic Linux shell skills. Plan half a day for the first setup.

The server is the one place where every room's entries meet. Station PCs in India, Sri Lanka and the UAE send their
entries to it, admins watch live trades and press Submit through it, and the reports come from it. If the server is
down, the station PCs keep recording and send their entries later; nothing typed is lost.

---

## 1. What you are building

```
 Station PCs and admin PCs (Windows app)
        │  HTTPS + WebSocket, port 443
        ▼
 ┌──────────── AWS ap-south-1 (Mumbai) ────────────┐
 │  Elastic IP ── EC2 t4g.small (Ubuntu 24.04)     │
 │                 ├─ Caddy: HTTPS certificate     │
 │                 └─ qtc-central (Docker)         │
 │                        │ TLS, port 5432         │
 │                        ▼                        │
 │                 RDS PostgreSQL 17 (private)     │
 │  Parameter Store: secrets  · CloudWatch: logs   │
 └─────────────────────────────────────────────────┘
 Google: admin sign-in only (no hosting on Google)
```

| Choice | Why |
|---|---|
| Mumbai region (ap-south-1) | Closest to most rooms; storing Sri Lanka and UAE data in India was approved. |
| One EC2 instance running Docker | The server keeps "who is online" and "who is watching" in memory, so it must run as **exactly one copy**. One small instance is the simplest way to guarantee that. |
| RDS PostgreSQL, not a database on the EC2 | Automatic backups, point-in-time restore, patching and (in production) a standby copy. |
| Caddy in front | Gets and renews the HTTPS certificate on its own; passes WebSockets through. |
| Parameter Store for secrets | Database password and signing key never sit in the repository or in a file someone copies around. |
| No SSH | You reach the server through Systems Manager Session Manager, so port 22 stays closed. |

## 2. What it costs

AWS list prices for Mumbai, on demand, December 2026, 730 hours a month. Tax and data transfer (small: entries are a few
hundred bytes) are extra. Reserved instances or a Savings Plan cut the compute part by about 40–60%.

| Item | Pilot | Production |
|---|---|---|
| EC2 t4g.small (2 vCPU, 2 GiB) | $8.18 | $8.18 |
| EC2 disk, 20 GB gp3 | $1.82 | $1.82 |
| Public IPv4 address | $3.65 | $3.65 |
| RDS PostgreSQL | db.t4g.micro, single zone: $15.33 | db.t4g.small, Multi-AZ: $61.32 |
| RDS storage, 20 GB gp3 | $2.62 | $5.24 (Multi-AZ) |
| Health check, alarms, logs | about $1 | about $2 |
| **About a month** | **$33** | **$82** |

Backups up to the size of the database are included. Prices come from the AWS Price List API on 22-Dec-2026.

## 3. Before you start

Collect these first.

- [ ] The DNS name for the server, for example `qtc.newjaisa.com`, and someone who can add a DNS record for it.
- [ ] The Google account of the first global admin (an @newjaisa.com address).
- [ ] The git commit or tag to deploy (from the development team; the work is on branch `feature/cr003-multisite`).
- [ ] An email address or group that should get alerts.

## 4. Step by step

### Step 1: Google sign-in client (once, about 15 minutes)

Admins sign in with their Google Workspace account. Google needs to know about the desktop app. This uses Google Cloud's
free console only; nothing is hosted on Google.

1. Open <https://console.cloud.google.com> with a NewJaisa Workspace admin account and create a project, for example
   `qtc-signin`.
2. **APIs & Services → OAuth consent screen:** user type **Internal** (only newjaisa.com accounts), app name
   `Quantity Control Center`, support email IT's address. Scopes: `openid`, `email`, `profile` only.
3. **APIs & Services → Credentials → Create credentials → OAuth client ID**, application type **Desktop app**, name
   `QCC desktop`.
4. Note the **client ID** and **client secret**.
   - The client ID goes on the server (Step 4) and into the app on each admin PC.
   - Google treats the secret of a desktop client as not truly secret, because it ships with the app. Still, keep it
     in Parameter Store and give it to admins only when they set up a PC; the app stores it encrypted.

### Step 2: Network and firewall (security groups)

Use the default VPC in ap-south-1. Create two security groups:

| Name | Inbound rules | Used by |
|---|---|---|
| `qtc-web` | TCP 80 from 0.0.0.0/0 (certificate checks); TCP 443 and UDP 443 from 0.0.0.0/0 | EC2 |
| `qtc-db` | TCP 5432 from security group `qtc-web` only | RDS |

Do not open port 22. If you know the fixed public IPs of every site and of the admins, you may limit 443 to those
addresses, but then any admin working from home or a phone hotspot is shut out. Keep port 80 open to everyone either
way: Let's Encrypt uses it to issue the certificate.

### Step 3: Database (RDS PostgreSQL 17)

**RDS → Create database → Standard create:**

| Setting | Pilot | Production |
|---|---|---|
| Engine | PostgreSQL 17 (latest minor) | same |
| Template / availability | Single-AZ | **Multi-AZ DB instance** |
| Instance identifier | `qtc-db` | `qtc-db` |
| Master username | `qtc_admin` | same |
| Master password | Self managed. Generate with `openssl rand -hex 24` (hex only: no `$` or quotes) | same |
| Instance class | db.t4g.micro | db.t4g.small |
| Storage | gp3, 20 GB, storage autoscaling on, max 100 GB | same |
| Connectivity | Don't connect to an EC2 resource; default VPC; **Public access: No**; security group `qtc-db` only | same |
| Initial database name (Additional configuration) | `qtc` | same |
| Backups | 7 days | 14 days or more |
| Encryption | On (default key) | same |
| Deletion protection | On | On |
| Performance Insights / Enhanced monitoring | Off | Performance Insights free tier on |

When it is ready, copy the **endpoint** (for example `qtc-db.xxxxxxxx.ap-south-1.rds.amazonaws.com`).

### Step 4: Secrets and settings (Parameter Store)

**Systems Manager → Parameter Store → Create parameter**, one for each line below. Use type **SecureString** (default
`aws/ssm` key) for the three marked secret, String for the rest. The name after `/qtc/prod/` is the server setting
name, with `__` for each level.

| Name | Value | Type |
|---|---|---|
| `/qtc/prod/ConnectionStrings__Central` | `Host=<RDS endpoint>;Port=5432;Database=qtc;Username=qtc_admin;Password=<DB password>;SSL Mode=VerifyFull;Root Certificate=/etc/qtc/rds-global-bundle.pem;Maximum Pool Size=50` | SecureString (secret) |
| `/qtc/prod/Auth__SigningKey` | Output of `openssl rand -base64 32` | SecureString (secret) |
| `/qtc/prod/Auth__ClientIds__0` | Google client ID from Step 1 | String |
| `/qtc/prod/Auth__HostedDomain` | `newjaisa.com` | String |
| `/qtc/prod/Bootstrap__GlobalAdminEmail` | The first global admin's Google address | String |
| `/qtc/google-desktop-client-secret` | Google client secret from Step 1 (not read by the server; kept here for IT to hand out) | SecureString (secret) |

The signing key signs admins' session tokens. If you change it, every admin has to sign in again.

### Step 5: Permissions for the server (IAM role)

**IAM → Roles → Create role → AWS service → EC2**, name `qtc-server`:

1. Attach the AWS managed policy **AmazonSSMManagedInstanceCore** (Session Manager).
2. Add this inline policy (replace `<account-id>`):

```json
{
  "Version": "2012-10-17",
  "Statement": [
    { "Effect": "Allow", "Action": "ssm:GetParametersByPath",
      "Resource": "arn:aws:ssm:ap-south-1:<account-id>:parameter/qtc/prod" },
    { "Effect": "Allow", "Action": "kms:Decrypt",
      "Resource": "*", "Condition": { "StringEquals": { "kms:ViaService": "ssm.ap-south-1.amazonaws.com" } } },
    { "Effect": "Allow", "Action": ["logs:CreateLogGroup", "logs:CreateLogStream", "logs:PutLogEvents", "logs:DescribeLogStreams"],
      "Resource": "arn:aws:logs:ap-south-1:<account-id>:log-group:/qtc/*" }
  ]
}
```

### Step 6: The server (EC2)

**EC2 → Launch instance:**

| Setting | Value |
|---|---|
| Name | `qtc-central` |
| Image | **Ubuntu Server 24.04 LTS, 64-bit (Arm)** |
| Instance type | t4g.small |
| Key pair | Proceed without a key pair (you use Session Manager) |
| Network | default VPC, public IP on, security group `qtc-web` |
| Storage | 20 GB gp3, encrypted |
| Advanced → IAM instance profile | `qtc-server` |
| Advanced → Termination protection | On |

Then **EC2 → Elastic IPs → Allocate**, and associate it with the instance, so the address never changes.
Finally **Actions → Monitor and troubleshoot → Manage CloudWatch alarms**: add an alarm on
**StatusCheckFailed_System** with the action **Recover this instance**.

Connect with **EC2 → the instance → Connect → Session Manager**, then install Docker, git and the AWS CLI:

```bash
sudo -i
apt-get update && apt-get install -y ca-certificates curl git
install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo $VERSION_CODENAME) stable" > /etc/apt/sources.list.d/docker.list
apt-get update && apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin
snap install aws-cli --classic
timedatectl set-timezone UTC     # the server works in UTC; screens show each viewer's own time
```

### Step 7: DNS name

At whoever hosts the DNS for newjaisa.com, add an **A record**: `qtc.newjaisa.com → <Elastic IP>`. Wait until
`nslookup qtc.newjaisa.com` returns the Elastic IP before Step 8, or the HTTPS certificate cannot be issued.

### Step 8: Deploy

Still in the Session Manager shell, as root:

```bash
mkdir -p /opt/qtc && cd /opt/qtc
git clone https://github.com/ashishprajapati-tech/Quantity-Tracker.git app
cd app && git checkout <tag or commit from the development team>
./deploy/aws/fetch-secrets.sh                      # writes /opt/qtc/qtc.env, readable by root only
echo "QTC_DOMAIN=qtc.newjaisa.com" > deploy/aws/.env
docker compose -f deploy/aws/docker-compose.yml up -d --build
```

The first build takes a few minutes. Then check:

```bash
docker compose -f deploy/aws/docker-compose.yml ps     # both services "running"
curl -s https://qtc.newjaisa.com/health                # {"status":"ok"}
```

In **CloudWatch → Log groups → /qtc/central** you should see `Created the first global admin` and
`Now listening on: http://[::]:8080`. On first start the server creates its tables itself.

### Step 9: First sign-in and set-up

1. Install Quantity Control Center version 2.0 (or later) on the global admin's PC.
2. Open **Central admin**:
   - Server address: `https://qtc.newjaisa.com`.
   - Client ID and client secret: from Step 1.
3. Click **Sign in with Google**, and sign in as the address in `Bootstrap__GlobalAdminEmail`.
4. Under **Set-up**:
   1. add the regions (India `Asia/Kolkata`, Sri Lanka `Asia/Colombo`, UAE `Asia/Dubai`);
   2. add the rooms;
   3. add the trade groups;
   4. put each room in its group;
   5. add the region and room admins.
5. On each room's PC, open **Multi-site**:
   - type the server address and a registration code from **Set-up → Rooms → Registration code for a PC**;
   - a code works once, within 30 minutes;
   - after registering, **Send earlier entries** uploads that PC's history once.

### Step 10: Alerts

1. **SNS → Topics → Create** a standard topic `qtc-alerts`. Subscribe the IT email address and confirm the email.
2. **Route 53 → Health checks → Create:**
   - endpoint `https://qtc.newjaisa.com/health`;
   - request interval 30 s;
   - failure threshold 3;
   - alarm to `qtc-alerts`.
   This tells you when admins and stations cannot reach the server from the internet.
3. **CloudWatch → Alarms**, all to `qtc-alerts`:
   - RDS `CPUUtilization` > 80% for 15 minutes;
   - RDS `FreeStorageSpace` < 2 GB;
   - RDS `DatabaseConnections` > 80;
   - EC2 `CPUUtilization` > 80% for 15 minutes.

## 5. Running it

### Updating to a new version

Updates take 10–30 seconds of downtime. Station PCs keep recording and catch up, and admin screens reconnect on their own.
Avoid updating in the middle of a busy trade.

```bash
sudo -i; cd /opt/qtc/app
aws rds create-db-snapshot --region ap-south-1 --db-instance-identifier qtc-db --db-snapshot-identifier qtc-before-$(date +%Y%m%d-%H%M)
git fetch && git checkout <new tag or commit>
docker compose -f deploy/aws/docker-compose.yml up -d --build
curl -s https://qtc.newjaisa.com/health
```

The new version updates the database tables itself when it starts. Keep the snapshot until the new version has run
for a week.

### Going back to the previous version

- **If the new version did not change the database** (ask the development team), check out the previous tag and run the
  same `up -d --build` command.
- **If it did change the database:**
  1. Restore the snapshot to a new instance, for example `qtc-db-restored`.
  2. Point `ConnectionStrings__Central` at the new endpoint.
  3. Run `fetch-secrets.sh` again, check out the previous tag, and start the server.

  Entries that arrived after the snapshot are still on the station PCs only if they had not synced yet. Plan updates when
  rooms are quiet.

### Changing a secret or setting

1. Edit the parameter in Parameter Store.
2. Run `./deploy/aws/fetch-secrets.sh`.
3. Run `docker compose -f deploy/aws/docker-compose.yml up -d --force-recreate qtc`.

### Backups and a restore drill

RDS keeps daily backups and lets you restore to any second within the retention period
(**RDS → qtc-db → Actions → Restore to point in time**). Once a quarter, practise:

1. Restore the latest backup to a new instance `qtc-db-drill`, with the same security group.
2. From the server, check the copy holds data:

   ```bash
   docker run --rm --network host postgres:17-alpine psql "host=<drill endpoint> dbname=qtc user=qtc_admin sslmode=require" -c 'select count(*) from "Entries";'
   ```

3. Delete the drill instance.

### Logs

- CloudWatch log groups `/qtc/central` (the server) and `/qtc/caddy` (HTTPS front).
- Every change an admin makes (set-up, Submit, override) is also in the audit log inside the app (**Central admin → Audit
  log**). The database does not allow audit rows to be changed or deleted.

## 6. Security checklist

- [ ] RDS public access is **No**; its security group allows only `qtc-web`.
- [ ] Port 22 is closed; access is through Session Manager only.
- [ ] Secrets are SecureString parameters only; `/opt/qtc/qtc.env` is mode 600.
- [ ] The Google consent screen is **Internal**.
- [ ] Deletion protection is on (RDS) and termination protection is on (EC2).
- [ ] The AWS root account has MFA and is not used day to day.
- [ ] When an admin leaves, set them to Retired in **Central admin → Set-up → Admins**. They are cut off on their next
  request. Suspending their Google account also cuts them off within 15 minutes.
- [ ] When a station PC is lost or replaced, **Revoke** it under **Set-up → Station PCs**.

## 7. Limits to know

- **Exactly one copy of the server.** Do not put it behind an auto-scaling group or start a second container. Two copies
  would each see only half of the online rooms. If one day you need more than one, the server first needs a shared
  store for presence (for example Redis); ask the development team.
- **Capacity.** On a developer laptop:
  - one trade group took about 70 entries a second;
  - at a busy peak of 33 entries a second, 95% were confirmed within 63 ms.

  The real numbers on AWS will be measured during the pilot (WP11).
- **Rate limits count the proxy, not each site.** Behind Caddy, the server sees every request as coming from Caddy, so
  its per-address limits act on all sites together:
  - sign-ins: 60 a minute;
  - station registrations: 10 a minute.

  That is plenty for normal use, but someone guessing registration codes would also hold up real registrations for a
  minute. A small server change to read the real address from Caddy is proposed and not yet made.
- **Clocks.** Station PCs warn when their clock is more than 2 seconds off the server's. Keep Windows time sync on.

## 8. When something is wrong

| What you see | Likely cause | What to do |
|---|---|---|
| `https://qtc…/health` does not answer; Caddy log says certificate failed | DNS not pointing at the Elastic IP yet, or port 80 closed | Fix DNS or the `qtc-web` rules; restart: `docker compose … restart caddy`. |
| Server log: `Auth:SigningKey is not set` | Parameter missing or `fetch-secrets.sh` not run | Create `/qtc/prod/Auth__SigningKey`, run the script, recreate `qtc`. |
| Server log: connection or SSL error to the database | Wrong endpoint or password, or `qtc-db` rule missing | Check the connection string parameter and the security groups. If the error is about the certificate, check that the connection string contains `Root Certificate=/etc/qtc/rds-global-bundle.pem`. |
| Admin sign-in: "Only @newjaisa.com Google accounts can sign in" | Personal Gmail used | Sign in with the Workspace account. |
| Admin sign-in: "is not an admin of Quantity Control Center" | Not added, or Retired | Add or reactivate under **Set-up → Admins**. |
| Admin sign-in fails at Google | Wrong client ID or secret on the PC, or `Auth__ClientIds__0` differs from the app's | Use the same client ID in both places. |
| A room shows OFFLINE and Submit is blocked | That room's PC lost its line, or the app is closed | Check the PC. The global admin can submit anyway with a reason. Its entries arrive later, go into the trade open at that moment, and are flagged Late if they were typed before that trade opened. |
| Station registration says "Too many requests" | More than 10 registrations a minute (all sites together) | Wait a minute and try again. |
