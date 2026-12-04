# Ashtavinayak Travel � Frontend API Reference

> **BASE URL CHANGED (Dec 2026)** — Migrated from Azure to Mumbai Ubuntu VPS.

**Base URL:** `https://ashtavinayak.itastourism.com`  
**Old URLs (decommissioned):** `https://ashtavinayak-travel.azurewebsites.net`, `https://ashtavinayak-api.azurewebsites.net` — DO NOT USE  
**Auth:** All endpoints require a JWT Bearer token (except User Login/Register/OTP).  
Include header: `Authorization: Bearer <token>`

**JWT Config:**
- Issuer: `AshtavinayakTravel`
- Audience: `AshtavinayakTravelApp`
- Token valid for **24 hours** � no refresh endpoint, redirect to OTP login on `401`

---

## ?? Recent Changes (October 2026)

### `POST /api/Booking/BookCar` � Updated Request Body
New fields added to `CarBookingDTOModel`:

| Field | Type | Required | Notes |
|---|---|---|---|
| `adults` | `int?` | No | Number of adults |
| `childwithseat` | `int?` | No | Children with seat |
| `childwithoutseat` | `int?` | No | Children without seat |
| `bookingDate` | `datetime?` | No | Date booking was made |
| `pickUpPointName` | `string?` | No | Pickup point name (text) |

```json
{
  "userId": 5, "packageId": 3, "carType": "Innova",
  "date": "2026-10-15T00:00:00", "time": "2026-10-15T14:30:00",
  "pickupPointId": null, "pickUpPointName": "Swargate", "droppoint": "Shirdi",
  "status": "Confirmed", "totalPayment": 10000.00, "advance": 4000.00,
  "adults": 2, "childwithseat": 1, "childwithoutseat": 0,
  "bookingDate": "2026-10-03T00:00:00",
  "transaction": { "amount": 4000, "paymentMethod": "Cash", "transactionReference": "TXN001" }
}
```

---

## ?? Authentication (User / OTP)

| Endpoint | Purpose |
|---|---|
| `POST /api/User/LoginByOTP` | Request OTP ? body: `{ "mobileNo": "9876543210" }` |
| `POST /api/User/VerifyOTP` | Verify OTP ? body: `{ "mobileNo": "...", "otp": "123456" }` ? returns token + userId |
| `POST /api/User/Register` | New user ? body: `{ "userName": "...", "mobileNo": "...", "email": "..." }` |

---

## ?? Agent API

### Register
`POST /api/Agent/Register` � `multipart/form-data`

| Field | Type | Notes |
|---|---|---|
| FullName, BusinessName, MobileNumber, Email, Address | string | required |
| Password | string | min 8 chars, 1 letter + 1 digit |
| ConfirmPassword | string | must match Password |
| AadhaarDocument, ShopActLicense, UdyamCertificate | file | PDF/JPG/PNG max 5MB |

Success: `{ "message": "Registration submitted. Pending admin approval.", "data": { "agentId": 14 } }`
> New agent **cannot login** until admin approves from admin panel.

### Login
`POST /api/Agent/Login` � body: `{ "mobileOrEmail": "9876543210", "password": "MyPassword1" }`
> Rate-limited: **5 attempts per 15 min** (HTTP 429 if exceeded).

### Resolve / Create Customer
`POST /api/Agent/ResolveCustomer` � Agent token required
```json
{ "customerName": "Suresh Patil", "customerPhone": "9123456789", "customerEmail": "suresh@example.com" }
```
Returns: `{ "userId": 231, "customerName": "Suresh Patil" }` � use this `userId` in booking body.

### Profile
`GET /api/Agent/Profile` � Agent token required

### My Bookings (Agent Dashboard)
`GET /api/Agent/MyBookings` � Agent token required. Auto-filtered by JWT � no userId param needed.
```json
{
  "data": [{
    "bookingId": 18, "customerName": "Parth", "customerContact": "9860646215",
    "tourName": "Ashtavinayak Darshan 2N/3D (Bus)", "tourDate": "2026-09-22T00:00:00Z",
    "totalSeats": 2, "amountCollected": 6000.00,
    "commissionPercentage": 5.00, "commissionAmount": 300.00, "status": "Confirmed"
  }]
}
```
> **IMPORTANT**: Use this for agent dashboard � NOT `/FamilyBookingHistory` or `/HistoryByUser`.

---

## ?? Packages & Categories

#### `GET /api/Package/GetPackageByCateGoryId?id={catId}&isCarType={bool}&destinationId={id}`

| Parameter | Notes |
|---|---|
| `id` | Category ID (ignored when isCarType=true) |
| `isCarType` | true = car packages, false = bus packages |
| `destinationId` | NEW � filter car packages by destination |

#### `GET /api/Package/GetPackagePrice/{cityId}/{categoryId}/{packageId}`
For car packages use `categoryId=7`.

**Bus packages � room sharing charges (new fields):**
```json
{
  "packageId": 1, "adultPrice": 3500,
  "singleSharingChargePerPerson": 800,
  "doubleSharingChargePerPerson": 500,
  "tripleSharingChargePerPerson": 300
}
```
Add `singleSharingChargePerPerson � persons` when user selects Single Sharing, etc. `null` if not set by admin.

| Endpoint | Description |
|---|---|
| `GET /api/Categorys/GetCategories` | All active categories |
| `GET /api/City` | All cities |
| `GET /api/TourDestinationApi/GetTourDestinationList` | Tour destinations for homepage |

---

## ?? Bus Bookings

#### `POST /api/Booking/CreateBookingWithSeats`
```json
{
  "userId": 5, "tripId": 12, "pickupPointId": 3, "droppoint": "Shirdi",
  "droppointId": 7, "bookingDate": "2026-10-03T00:00:00", "roomType": "Double",
  "status": "Confirmed", "totalPayment": 15000.00, "advance": 5000.00,
  "seatNumbers": ["A1","A2","B3"], "adults": 2, "childwithseat": 1, "childwithoutseat": 0,
  "categoryId": 1, "cityId": 2
}
```

#### `GET /api/Booking/HistoryByUser/{userId}`
New fields in response: `customerName`, `customerContact`, `commissionAmount` (null if no agent).

#### `POST /api/Booking/UpdatePayment`
```json
{ "bookingId": 10, "amount": 5000, "paymentMethod": "UPI", "transactionReference": "UPI123" }
```

#### `GET /api/Booking/DownLoadInvoice/{bookingId}`
Invoice details.

---

## ?? Car Bookings

#### `POST /api/Booking/BookCar` � *(See full body in Recent Changes above)*

**Extra charges:**
`total = CarPackagePrice + (extraAdults � AdultPrice) + (kidsWithSeat � Child3To8YrswithSeat) + (kidsWithoutSeat � Child3To8YrsWithoutSeat)`

#### `GET /api/Booking/FamilyBookingHistory/{userId}`
New fields in response: `customerName`, `customerContact`, `commissionAmount`, `carType`, `totalPayment`.

---

## ?? Seats & Trips

| Endpoint | Description |
|---|---|
| `GET /api/Trip` | All trips |
| `GET /api/Trip/TripsByPackage/{packageId}` | Trips by package |
| `GET /api/Trip/Available/{tripId}` | Available seat count |
| `GET /api/Trip/BookingSeats/{tripId}` | Booked seats |
| `GET /api/TripRoute/{cityId}/{packageId}` | Pickup + drop route |
| `GET /api/Pickup/city/{cityId}` | Pickup points for a city |
| `GET /api/Package/GetDropPointByCityIdAsync/{cityId}` | Drop points for a city |
| `GET /api/BookingSeat/GetAvailableSeats/{tripId}` | Available seats |
| `POST /api/BookingSeat/BookSeats` | Book specific seats |

---

## ?? Transactions

| Endpoint | Description |
|---|---|
| `GET /api/Transaction?page=1&pageSize=20` | All transactions (paginated) |
| `POST /api/Transaction` | Create record |
| `GET /api/Transaction/{id}` | Single transaction |
| `PUT /api/Transaction/{id}` | Update |
| `DELETE /api/Transaction/{id}` | Delete |

---

## PayGlocal Payment Flow (Razorpay Removed)

1. **Initiate payment fresh on every Pay tap** (never reuse an old `gid`):
   - `POST /api/PayGlocal/InitiatePayment`
   - Body: `{ "amount": 10.50, "userId": 1, "firstName": "...", "lastName": "...", "email": "...", "phone": "..." }`
   - Response: `{ "message": "...", "data": { "gid": "gl_o-...", "redirectUrl": "https://...", "status": "INPROGRESS", "merchantTxnId": "..." } }`
   - Redirect user to `data.redirectUrl`.
2. **Verify payment after checkout return:**
   - `GET /api/PayGlocal/VerifyPayment?gid=<NEW_GID>` (poll up to 5 times with ~2s delay if `status` is `"PENDING"` or `"INPROGRESS"`).
   - Success when `paid === true` (`status` is `"SENT_FOR_CAPTURE"` or `"AUTHORIZED"`).
3. **Create booking:**
   - Call `POST /api/Booking/CreateBookingWithSeats` or `POST /api/Booking/BookCar` with `transaction.paymentMethod: "PayGlocal"` and `transaction.transactionReference: "<NEW_GID>"`.
   - Server-side `BookingService` verifies `PayGlocalTransactions` status (`SENT_FOR_CAPTURE` / `AUTHORIZED`) before creating the booking.
4. **Webhook:** `POST /api/PayGlocal/Callback` (`AllowAnonymous`, receives `x-gl-token` JWS from PayGlocal servers).
---

## ?? Dashboard & Notifications

| Endpoint | Description |
|---|---|
| `GET /api/Dashdata` | Summary stats |
| `GET /api/Dashdata/RecentBookings` | Recent bookings |
| `GET /api/Notification/GetUserNotifications/{userId}` | User notifications |
| `POST /api/Notification/SendNotificationsForTrip/{tripId}` | Push to trip passengers |

---

## ?? Agent vs Customer: Correct Endpoints

| Use Case | Endpoint | Token |
|---|---|---|
| Customer car bookings | `GET /api/Booking/FamilyBookingHistory/{userId}` | Customer JWT |
| Customer bus bookings | `GET /api/Booking/HistoryByUser/{userId}` | Customer JWT |
| **Agent dashboard bookings** | `GET /api/Agent/MyBookings` | Agent JWT |

> The agent `agentId` and their personal `userId` are **separate records**. Always use `/api/Agent/MyBookings` for the agent dashboard.

---

## ?? Important Notes

1. **JWT**: Handle `401` by redirecting to OTP login flow.
2. **Seat Numbers**: Send as array `["A1","A2"]`.
3. **Car Booking Price**: Server recomputes `totalPayment` � client-submitted price is **ignored**.
4. **Agent Bookings**: JWT with `Role=Agent` auto-triggers commission calculation.
5. **Category Name**: Do **NOT** hardcode `"Ashtavinayak by Car"` � use dynamic `CategoryName` from API.
6. **Errors**: All server errors ? `{ "message": "An unexpected error occurred. Please try again." }`
7. **Health**: `GET /health/live` and `GET /health/ready` � no auth required.
8. **Swagger**: Only available in Development environment, not in Production.

---

## ?? Known Limitations

| Item | Status |
|---|---|
| Car bookings via agent with commission | Not yet built |
| Agent forgot password / reset | Not yet built |
| JWT refresh token | Not built � re-login after 24h |
| Payment webhook verification | Implemented for PayGlocal (/api/PayGlocal/Callback + VerifyPayment + booking guard) |
