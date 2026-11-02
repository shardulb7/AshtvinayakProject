# Ashtavinayak Yatra - Backend API & Admin Panel

ASP.NET Core 8 web application serving both:
- **REST API** consumed by the mobile app (React Native frontend)
- **Admin Panel** (MVC Razor Views) for managing bookings, packages, trips

## Live Server

| | |
|---|---|
| **URL** | https://ashtavinayak-travel.azurewebsites.net |
| **Admin Login** | Username: `admin` |
| **Azure Account** | itastourism@gmail.com |
| **Health** | `/health/live` and `/health/ready` |

## Tech Stack

- ASP.NET Core 8 (.NET 8 LTS)
- Entity Framework Core (SQL Server)
- Serilog (structured logging)
- BCrypt (admin password hashing)
- Razorpay (payment gateway - live key configured)
- Bulk SMS via bulksmspune.mobi (OTP + booking confirmation)
- Azure App Service B1 (Linux) + Azure SQL Basic

## Project Structure

```
AshtavinayakApp/          Main project (API + Admin Panel)
  Controllers/            MVC + API controllers
  Models/                 EF Core entity models + DTOs
  Views/                  Razor admin panel views
  Migrations/             EF Core database migrations
  Services/               Booking, SMS, Razorpay, Agent services
  HealthChecks/           /health/live and /health/ready endpoints
  Program.cs              App startup, DI, middleware, DB seed
AshtavinayakApp.Tests/    Unit tests
docs/                     API reference, changelog, deployment guide
```

## Local Development

```bash
# 1. Clone & restore
git clone <repo>
cd AshtavinayakApp
dotnet restore

# 2. Set secrets (appsettings.Development.json or user secrets)
# See .env.example for required keys

# 3. Run
dotnet run
# Admin panel: https://localhost:7289
# Swagger:     https://localhost:7289/swagger
```

## Deploy to Azure

See `docs/DEPLOYMENT.md` for the full Azure deployment guide.

```powershell
dotnet publish -c Release -o ./publish
Compress-Archive -Path ./publish/* -DestinationPath app.zip
# Then deploy via Kudu REST API (see docs/DEPLOYMENT.md)
```

## Documentation

| File | Purpose |
|---|---|
| `docs/API_REFERENCE.md` | Complete REST API reference for the frontend team |
| `docs/CHANGELOG.md` | All bug fixes and changes with dates |
| `docs/DEPLOYMENT.md` | Step-by-step Azure deployment guide |
| `docs/CODEBASE_AUDIT.md` | Known issues and technical debt |
| `SETUP.md` | Local dev environment setup |

## Key API Endpoints

| Method | Endpoint | Description |
|---|---|---|
| POST | `/api/User/Login` | User login - returns JWT token |
| POST | `/api/Booking/BookCar` | Car package booking (Razorpay) |
| POST | `/api/Booking/CreateBookingWithSeats` | Bus seat booking |
| GET | `/api/Booking/FamilyBookingHistory/{userId}` | Car booking history |
| GET | `/api/Booking/HistoryByUser/{userId}` | Bus booking history |
| POST | `/api/RazorPay/CreateOrder` | Create Razorpay payment order |
| GET | `/health/live` | Liveness check |
| GET | `/health/ready` | Readiness + DB check |