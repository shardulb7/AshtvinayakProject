# Ashtavinayak Yatra - Backend API & Admin Panel

ASP.NET Core 8 web application serving both:
- **REST API** consumed by the mobile app (React Native frontend)
- **Admin Panel** (MVC Razor Views) for managing bookings, packages, trips, and agents

## Live Server

| | |
|---|---|
| **URL** | https://ashtavinayak.itastourism.com |
| **Admin Login** | Username: `admin` (`/Home/Login`) |
| **Hosting** | Ubuntu 22.04 LTS VPS (Mumbai — `vps-qiqv`, 2 vCPU / 6 GB RAM) |
| **Web Server** | AIC Cloud Caddy TLS → Nginx (`:80`) → Kestrel (`127.0.0.1:5000`) |
| **Database** | SQL Server 2022 Express (`localhost`, automated nightly backups) |
| **Health** | `/health/live` and `/health/ready` |

*(Previous Azure server `ashtavinayak-travel.azurewebsites.net` was decommissioned in December 2026.)*

## Tech Stack

- ASP.NET Core 8 (.NET 8 LTS)
- Entity Framework Core (SQL Server 2022 Express)
- Serilog (structured logging) & systemd (`journalctl -u ashtavinayak`)
- BCrypt (admin & agent password hashing)
- **PayGlocal PROD** (JWE/JWS PayCollect, callback verification & booking guard)
- **Bulk SMS** via `bulksmspune.mobi` (OTP + booking/vehicle alerts, routed via Cloudflare Worker relay)
- **QuestPDF** (GST tax invoice PDF generation)

## Project Structure

```text
AshtavinayakApp/          Main project (API + Admin Panel)
  Controllers/            MVC + API controllers (incl. PayGlocalController)
  Models/                 EF Core entity models + DTOs (incl. PayGlocalTransaction)
  Views/                  Razor admin panel views
  Migrations/             EF Core database migrations
  Services/               Booking, SMS, PayGlocal, Agent, DocumentStorage services
  HealthChecks/           /health/live and /health/ready endpoints
  keys/                   PayGlocal RSA PEM keys (gitignored — never commit)
  Program.cs              App startup, DI, Reverse Proxy headers, static case map, DB seed
AshtavinayakApp.Tests/    Unit tests
docs/                     API reference, changelog, deployment guide, summary
```

## Local Development

```bash
# 1. Clone & restore
git clone <repo>
cd AshtavinayakApp
dotnet restore

# 2. Set secrets in appsettings.Development.json or user secrets
# (ConnectionStrings:DefaultConnection, JwtSettings:*, SmsGateway:*, Admin:*)

# 3. Run
dotnet run
# Admin panel: https://localhost:7289
# Swagger:     https://localhost:7289/swagger
```

## Deploy to VPS

See `docs/DEPLOYMENT.md` for the full VPS setup, environment variables, and backup guide.

```powershell
# On local Windows PC:
dotnet publish "AshtavinayakApp\AshtavinayakAPP.csproj" -c Release -r linux-x64 --self-contained false -o ".\publish-vps"
tar -czf ".\publish-vps.tar.gz" -C ".\publish-vps" .
scp -o Port=<SSH_PORT> publish-vps.tar.gz root@<VPS_IP>:/root/
```

```bash
# On VPS:
tar -xzf /root/publish-vps.tar.gz -C /var/www/ashtavinayak
chown -R www-data:www-data /var/www/ashtavinayak
systemctl restart ashtavinayak
```

## Documentation

| File | Purpose |
|---|---|
| `docs/API_REFERENCE.md` | Complete REST API reference for the frontend team |
| `docs/CHANGELOG.md` | All bug fixes, migrations, and changes with dates |
| `docs/DEPLOYMENT.md` | VPS architecture, env vars, deploy & backup runbook |
| `docs/PROJECT_SUMMARY.md` | Plain-language overview of features and milestones |
| `docs/CODEBASE_AUDIT.md` | Historical audit notes and technical debt |
| `SETUP.md` | Local dev environment setup |

## Key API Endpoints

| Method | Endpoint | Description |
|---|---|---|
| POST | `/api/User/LoginByOTP` | Send OTP SMS to registered mobile number |
| POST | `/api/User/VerifyOTP` | Verify OTP and return JWT token |
| POST | `/api/PayGlocal/InitiatePayment` | Initiate PayGlocal checkout (`gid` + `redirectUrl`) |
| GET | `/api/PayGlocal/VerifyPayment?gid=...` | Verify PayGlocal payment status before booking |
| POST | `/api/PayGlocal/Callback` | Server-to-server PayGlocal JWS callback |
| POST | `/api/Booking/BookCar` | Car package booking (requires verified PayGlocal txn) |
| POST | `/api/Booking/CreateBookingWithSeats` | Bus seat booking (requires verified PayGlocal txn) |
| GET | `/api/Booking/FamilyBookingHistory/{userId}` | Car booking history |
| GET | `/api/Booking/HistoryByUser/{userId}` | Bus booking history |
| GET | `/api/Booking/DownLoadInvoice/{bookingId}` | Download Base64 GST PDF invoice |
| GET | `/health/live` | Liveness check |
| GET | `/health/ready` | Readiness + DB check |
