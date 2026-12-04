# Deployment Guide (Mumbai Ubuntu 22.04 VPS)

The application is deployed as a standard ASP.NET Core 8 web app (MVC Admin Panel + REST API) on an **Ubuntu 22.04 LTS VPS** in Mumbai (`vps-qiqv`), backed by **SQL Server 2022 Express** on the same host.

*(Previously hosted on Azure App Service B1 + Azure SQL Basic; migrated in Dec 2026 to cut monthly infrastructure cost from ~₹1,700/mo to ~₹799–848/mo, and Azure `rg-itas-tourism` has been decommissioned.)*

---

## Production Architecture

```text
Internet (HTTPS)
   │
   ▼
AIC Cloud Edge (Caddy TLS proxy — handles SSL for *.aiccloud.online & custom domain)
   │  X-Forwarded-Proto: https
   ▼
Nginx (:80 on VPS) — preserves X-Forwarded-Proto, client_max_body_size 25M
   │
   ▼
systemd: ashtavinayak.service (127.0.0.1:5000, User=www-data)
   │
   ├─► SQL Server 2022 Express (localhost:1433, Database=AshtavinayakDB)
   ├─► PayGlocal PROD (https://api.payglocal.in, RSA PEM keys in keys/)
   └─► SMS Gateway (bulksmspune.mobi via Cloudflare Worker HTTPS relay)
```

### Important Hosting Notes
1. **Reverse Proxy & HTTPS (`ForwardedHeaders`):** Ports 80/443 on the edge IP are managed by AIC Cloud's Caddy proxy, which terminates TLS and forwards HTTP to Nginx on port 80. Nginx preserves `X-Forwarded-Proto` via `$real_scheme`, and `Program.cs` calls `app.UseForwardedHeaders(...)` before `UseHttpsRedirection()` so HTTPS redirects and secure admin session cookies work cleanly.
2. **Case-Sensitive Static Files:** Many Razor views reference assets with mixed casing (e.g. `~/CSS/Category/index.css`, `~/images/ganpati.png`). `Program.cs` indexes `wwwroot/` at startup so static requests resolve case-insensitively on Linux.
3. **Document Storage & Keys:**
   - Agent KYC PDFs default to `/var/www/ashtavinayak/App_Data/documents` (outside `wwwroot`, owned by `www-data`).
   - PayGlocal RSA PEM keys live in `/var/www/ashtavinayak/keys/` (`merchant_private.pem`, `payglocal_public.pem` — gitignored, never committed).
   - Data Protection keys persist in `/var/www/ashtavinayak/keys/` alongside SQL-backed `SessionCache` so admin sessions survive restarts.
4. **SMS Gateway Relay (`bulksmspune.mobi`):** `180.179.215.100` drops direct TCP connections from the Mumbai OVH VPS IP (`148.113.10.119`). `SmsGateway__BaseUrl` points to a secret-path Cloudflare Worker relay (free tier, 100k req/day), and the `SmsGateway` `HttpClient` uses a 15-second timeout to prevent 504 hangs.

---

## Production Environment File

Secrets and runtime overrides are stored on the VPS in `/etc/ashtavinayak/ashtavinayak.env` (`chmod 600`, referenced via systemd `EnvironmentFile=`) so code deploys never overwrite secrets.

| Variable | Required? | Notes |
|---|---|---|
| `ConnectionStrings__DefaultConnection` | **Yes** | `Server=localhost;Database=AshtavinayakDB;User Id=sa;Password=<SA_PASSWORD>;TrustServerCertificate=True;` |
| `JwtSettings__SecretKey` | **Yes** | Minimum 32 chars, random. Signs User & Agent JWTs |
| `JwtSettings__Issuer` | **Yes** | `AshtavinayakTravel` |
| `JwtSettings__Audience` | **Yes** | `AshtavinayakTravelApp` |
| `Admin__Username` | **Yes** | Admin panel login username |
| `Admin__PasswordHash` | **Yes** | BCrypt hash (`$2a$...`). Keep single-quoted `'EOF'` when writing via heredoc so `$` is not expanded |
| `SmsGateway__User` / `SmsGateway__Password` | **Yes** | BulkSMSPune credentials |
| `SmsGateway__BaseUrl` | **Yes (on VPS)** | Cloudflare Worker relay URL (`https://<worker>.workers.dev/<secret_path>`) |
| `PayGlocal__CallbackUrl` | **Yes** | `https://ashtavinayak.itastourism.com/api/PayGlocal/Callback` (overrides `appsettings.json` if needed) |
| `PayGlocal__MerchantId` / `PrivateKeyId` / `PublicKeyId` / `BaseUrl` / `*KeyPath` | Set in `appsettings.json` | PROD PayGlocal config + `keys/merchant_private.pem`, `keys/payglocal_public.pem` |
| `Cors__AllowedOrigins__0` | Optional | Set if a browser frontend calls the API directly |
| `Testing__Key` | **Do NOT set in Prod** | Leave unset so `/api/User/TestLogin` and `/api/bypass/login` return `404` |

---

## Deploying Updates to the VPS

### 1. Publish & Upload (Local Windows PC)
```powershell
cd "c:\Users\Lenovo\Desktop\Tour"
dotnet publish "AshtavinayakApp\AshtavinayakAPP.csproj" -c Release -r linux-x64 --self-contained false -o ".\publish-vps"
tar -czf ".\publish-vps.tar.gz" -C ".\publish-vps" .
scp -o Port=<SSH_PORT> publish-vps.tar.gz root@<VPS_IP>:/root/
```

### 2. Extract & Restart (VPS SSH)
```bash
tar -xzf /root/publish-vps.tar.gz -C /var/www/ashtavinayak
chown -R www-data:www-data /var/www/ashtavinayak
systemctl restart ashtavinayak
```

### 3. Verify Deployment
```bash
curl -s https://ashtavinayak.itastourism.com/health/ready; echo
journalctl -u ashtavinayak -n 30 --no-pager
```
Expected `/health/ready` output: **`Healthy`** (HTTP 200).

---

## Automated Database Backups

- Script: `/usr/local/bin/backup-ashtavinayak-db.sh`
- Schedule: Daily at **2:00 AM** via `root` crontab (`0 2 * * *`), logging to `/var/log/ashtavinayak-backup.log`
- Destination: `/var/backups/ashtavinayak/` (owned by `mssql:mssql`)
- Retention: Deletes `.bak` files older than 7 days (`find ... -mtime +7 -delete`)

Manual backup check:
```bash
/usr/local/bin/backup-ashtavinayak-db.sh && ls -lh /var/backups/ashtavinayak/
```

---

## Health Check Endpoints

- `GET /health/live` — process liveness check (no DB dependency)
- `GET /health/ready` — verifies live SQL Server (`AshtavinayakDB`) connectivity

---

## Known Notes / Deferred Items

- `EPPlus.Core` (admin "Export to Excel") still carries legacy transitive dependency advisories (`System.Data.SqlClient`, `System.Text.RegularExpressions`) — deferred intentionally.
- No automated CI/CD pipeline is configured; deployments use the manual `dotnet publish` + `tar` + `scp` workflow above.
