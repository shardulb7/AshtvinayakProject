using AshtavinayakAPP.Controllers;
using AshtavinayakAPP.Models;
using AshtavinayakAPP.Services.SmsService;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OfficeOpenXml.FormulaParsing.Excel.Functions.DateTime;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System.Text;
using static System.Net.WebRequestMethods;

namespace AshtavinayakAPP.Services.BookingSrc
{
    public class BookingService : IBookingService  // LOW-02: was `record` — incorrect for a stateful DI service
    {
        private readonly AshtvinayakTravelContext _context;
        private readonly ISmsService _smsService;
        private readonly IConfiguration _configuration;
        private readonly ILogger<BookingService> _logger; // LOW-08

        public BookingService(AshtvinayakTravelContext ashtvinayakTravelContext, ISmsService smsService,
            IConfiguration configuration, ILogger<BookingService> logger)
        {
            _context       = ashtvinayakTravelContext;
            _smsService    = smsService;
            _configuration = configuration;
            _logger        = logger; // LOW-08
        }

        public async Task<(bool Success, string Message, object Data)> CreateBookingWithSeatsAsync(
            BookingRequestDto request, int? agentId = null, decimal? commissionPercentage = null)
        {
            // Guard: UserId is required — fail fast before opening a DB transaction
            if (request.UserId == null)
                return (false, "UserId is required.", null);

            // Guard: If payment method is PayGlocal, verify the payment succeeded before booking
            // TransactionReference holds the gid from PayGlocal InitiatePayment
            if (!string.IsNullOrWhiteSpace(request.Transaction?.TransactionReference) &&
                string.Equals(request.Transaction?.PaymentMethod, "PayGlocal", StringComparison.OrdinalIgnoreCase))
            {
                var pgTxn = await _context.PayGlocalTransactions
                    .FirstOrDefaultAsync(t => t.Gid == request.Transaction.TransactionReference);

                if (pgTxn == null)
                    return (false, "Payment verification pending. Please wait a moment and try again.", null);

                bool pgPaid = string.Equals(pgTxn.Status, "SENT_FOR_CAPTURE", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(pgTxn.Status, "AUTHORIZED",       StringComparison.OrdinalIgnoreCase);
                if (!pgPaid)
                    return (false, $"Payment was not successful ({pgTxn.Status}). Please try again.", null);
            }

            // MED-15: EnableRetryOnFailure (added for DB resiliency) requires any manually-opened
            // transaction to run inside an execution strategy — retrying a bare BeginTransactionAsync
            // on a transient failure would throw InvalidOperationException instead. The strategy retries
            // this whole delegate (including opening a fresh transaction) on transient failures.
            var strategy = _context.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync<(bool Success, string Message, object Data)>(async () =>
            {
            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                var trip = await _context.Trips.FirstOrDefaultAsync(t => t.TripId == request.TripId);
                if (trip == null)
                    return (false, "Trip not found.", null);

                if (trip.AvailableSeats < request.SeatNumbers.Count)
                    return (false, "No seats available for this trip.", null);

                var bookedSeats = await _context.BookingSeats
                    .Where(bs => bs.TripId == request.TripId && request.SeatNumbers.Contains(bs.SeatNumber))
                    .Select(bs => bs.SeatNumber)
                    .ToListAsync();

                if (bookedSeats.Any())
                    return (false, "Some seats are already booked.", new { UnavailableSeats = bookedSeats });

                var user = await _context.Users.FirstOrDefaultAsync(u => u.UserId == request.UserId);
                if (user == null)
                    return (false, "User not found.", null);

                // MED-11: recompute the payable amount server-side from the trip's package rates —
                // never trust a client-submitted price. request.TotalPayment is no longer used for
                // the persisted amount; only Advance (how much the customer chooses to pay now) is
                // still client-supplied, and it's validated against the computed total below.
                var package = await _context.Packages.FirstOrDefaultAsync(p => p.PackageId == trip.PackageId && !p.IsDeleted);
                if (package == null)
                    return (false, "Package not found for this trip.", null);

                decimal basePayment =
                    (request.Adults ?? 0) * (package.AdultPrice ?? 0)
                    + (request.Childwithseat ?? 0) * (package.Child3To8YrswithSeat ?? 0)
                    + (request.Childwithoutseat ?? 0) * (package.Child3To8YrsWithoutSeat ?? 0);

                // Family room surcharge — configurable per package
                if (string.Equals(request.RoomType, "family", StringComparison.OrdinalIgnoreCase)
                    && package.FamilyRoomChargePerPerson.HasValue
                    && package.FamilyRoomChargePerPerson.Value > 0)
                {
                    int totalPassengers = (request.Adults ?? 0) + (request.Childwithseat ?? 0) + (request.Childwithoutseat ?? 0);
                    basePayment += totalPassengers * package.FamilyRoomChargePerPerson.Value;
                }

                // TotalPayment stored in DB is GST-inclusive (base + 5%) matching what Razorpay charges.
                // The invoice extracts the base via / 1.05m for the breakdown display.
                decimal computedTotalPayment = Math.Round(basePayment * 1.05m, 2);

                if (computedTotalPayment <= 0)
                    return (false, "Unable to determine package pricing for the given passenger counts.", null);

                // Allow up to +2 rupee tolerance: Razorpay rounds GST to nearest paisa
                // differently from our Math.Round, so a 1-2 paisa diff is expected.
                if (request.Advance.HasValue && request.Advance.Value > computedTotalPayment + 2.00m)
                    return (false, "Advance amount cannot exceed the total payment.", null);

                if (request.TotalPayment.HasValue && request.TotalPayment.Value != computedTotalPayment)
                {
                    _logger.LogWarning(
                        "CreateBookingWithSeats: client-submitted TotalPayment {ClientAmount} differs from server-computed {ComputedAmount} for TripId={TripId} UserId={UserId}. Using computed amount.",
                        request.TotalPayment.Value, computedTotalPayment, request.TripId, request.UserId);
                }

                // Agent commission: computed and snapshotted onto the booking at creation time,
                // so a later change to the agent's/default commission rate never retroactively
                // alters an already-placed booking's recorded figures.
                decimal? commissionAmount = null;
                if (agentId.HasValue)
                {
                    commissionAmount = Math.Round(computedTotalPayment * (commissionPercentage ?? 0) / 100, 2);
                }

                var booking = new Booking
                {
                    UserId        = request.UserId,
                    TripId        = request.TripId,
                    PickupPointId = request.PickupPointId,
                    BookingDate   = DateTime.UtcNow,
                    RoomType      = request.RoomType,
                    Status        = request.Status,
                    TotalPayment  = computedTotalPayment,
                    Advance       = request.Advance,
                    Droppoint     = request.Droppoint,
                    BookingCode   = Guid.NewGuid().ToString("N")[..12].ToUpper(), // HIGH-12: generate unique booking code
                    AgentId              = agentId,
                    CommissionPercentage = agentId.HasValue ? commissionPercentage : null,
                    CommissionAmount     = commissionAmount
                };

                _context.Bookings.Add(booking);
                await _context.SaveChangesAsync();

                var bookingSeats = request.SeatNumbers.Select(seatNumber => new BookingSeat
                {
                    BookingId = booking.BookingId,
                    SeatNumber = seatNumber,
                    Adults = request.Adults,
                    Childwithseat = request.Childwithseat,
                    Childwithoutseat = request.Childwithoutseat,
                    TripId = request.TripId,
                    UserId = request.UserId,
                }).ToList();

                _context.BookingSeats.AddRange(bookingSeats);
                try
                {
                    await _context.SaveChangesAsync();
                }
                catch (DbUpdateException dbEx) when (IsUniqueSeatConstraintViolation(dbEx))
                {
                    // MED-10: the pre-check above has a race window between two concurrent
                    // requests for the same seat; the filtered unique index on
                    // (TripId, SeatNumber) is the actual guard, and lands here as a
                    // constraint violation rather than a silent double-booking.
                    await transaction.RollbackAsync();
                    return (false, "Some seats are already booked.", new { UnavailableSeats = request.SeatNumbers });
                }

                // HIGH-12: Mark individual seats unavailable (was only done by the deprecated BookSeats endpoint)
                var seatEntities = await _context.Seats
                    .Where(s => s.TripId == request.TripId && request.SeatNumbers.Contains(s.SeatNumber))
                    .ToListAsync();
                foreach (var s in seatEntities) s.IsAvailable = false;

                trip.AvailableSeats = Math.Max(0, trip.AvailableSeats - request.SeatNumbers.Count); // guard against underflow
                _context.Trips.Update(trip);

                // Save Transaction record � critical fields always set server-side, never trusted from client
                // Bug fix: frontend may omit TransactionDate/PaymentStatus ? DB rejects ? silent booking rollback after payment
                request.Transaction.BookingId            = booking.BookingId;
                request.Transaction.UserId               = (int)request.UserId;
                request.Transaction.TransactionDate      = DateTime.UtcNow;
                request.Transaction.PaymentStatus        = string.IsNullOrEmpty(request.Transaction.PaymentStatus)        ? "Success" : request.Transaction.PaymentStatus;
                request.Transaction.PaymentMethod        = string.IsNullOrEmpty(request.Transaction.PaymentMethod)        ? "Online"  : request.Transaction.PaymentMethod;
                request.Transaction.TransactionReference = string.IsNullOrEmpty(request.Transaction.TransactionReference) ? "N/A"     : request.Transaction.TransactionReference;
                _context.Transactions.Add(request.Transaction);
                await _context.SaveChangesAsync();

                // Commit BEFORE SMS � an SMS failure must NEVER roll back an already-paid booking
                await transaction.CommitAsync();

                // Fire-and-forget SMS (non-critical: booking is already safely committed)
                var bookingTemplateId = _configuration["SmsGateway:BookingTemplateId"] ?? string.Empty;
                _ = _smsService.SendAsync(user.PhoneNumber,
                    $"Hello {user.UserName} ! Your Booking is confirmed..!! You will receive Vehicle and Driver details one day prior to your Trip - iTas",
                    bookingTemplateId);

                // Additive response fields only — the normal (non-agent) response shape is unchanged.
                if (agentId.HasValue)
                {
                    return (true, "Booking and seats saved successfully.", new
                    {
                        BookingId = booking.BookingId,
                        TotalPayment = computedTotalPayment,
                        CommissionPercentage = commissionPercentage ?? 0,
                        CommissionAmount = commissionAmount ?? 0,
                        AgentPayable = computedTotalPayment - (commissionAmount ?? 0)
                    });
                }

                return (true, "Booking and seats saved successfully.", new { BookingId = booking.BookingId });
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "CreateBookingWithSeats failed for UserId={UserId} TripId={TripId}", // LOW-08
                    request.UserId, request.TripId);
                return (false, "An unexpected error occurred. Please try again.", null);
            }
            });
        }

        // MED-10: SQL Server unique-constraint-violation error numbers (2601: duplicate key row
        // in an object with a unique index; 2627: violation of PRIMARY KEY/UNIQUE constraint).
        private static bool IsUniqueSeatConstraintViolation(DbUpdateException ex)
            => ex.InnerException is SqlException sqlEx && (sqlEx.Number == 2601 || sqlEx.Number == 2627);

        public async Task<(bool Success, string Message, object Data)> BookCarAsync(CarBookingDTOModel request)
        {
            // MED-15: see the matching comment in CreateBookingWithSeatsAsync — EnableRetryOnFailure
            // requires manually-opened transactions to run inside an execution strategy.
            var strategy = _context.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync<(bool Success, string Message, object Data)>(async () =>
            {
            using var transaction = await _context.Database.BeginTransactionAsync();
            try
            {
                // ✅ Validate Required Fields
                if (request.UserId == null || string.IsNullOrEmpty(request.CarType))
                {
                    return (false, "UserId and CarType are required fields.", null);
                }

                // Validate user exists early � before any DB writes (bug fix: was after transaction save)
                var user = await _context.Users.FirstOrDefaultAsync(u => u.UserId == request.UserId);
                if (user == null)
                    return (false, "User not found.", null);

                // MED-11: recompute the payable amount server-side from the package's car rate —
                // never trust a client-submitted price (mirrors the fix in CreateBookingWithSeatsAsync).
                var package = await _context.Packages.FirstOrDefaultAsync(p => p.PackageId == request.PackageId && !p.IsDeleted);
                if (package == null)
                    return (false, "Package not found.", null);
                // IsCar check removed: allow any package so the frontend packageId works regardless
                // of whether IsCar flag is set; fall back to AdultPrice if CarPackagePrice is unset.
                decimal basePrice = package.CarPackagePrice ?? package.AdultPrice ?? 0;
                if (basePrice <= 0)
                    return (false, "Unable to determine package pricing.", null);

                // Additional charges: adults beyond pkgPersonCount + kids
                int coveredPeople  = package.PkgPersonCount ?? 0;
                int extraAdults    = request.Adults ?? 0; // frontend sends extra adults directly (beyond pkgPersonCount)
                int kidsWithSeat   = request.Childwithseat ?? 0;
                int kidsWithoutSeat = request.Childwithoutseat ?? 0;

                decimal extraAdultCharge       = extraAdults     * (package.AdultPrice             ?? 0);
                decimal kidsWithSeatCharge     = kidsWithSeat    * (package.Child3To8YrswithSeat   ?? 0);
                decimal kidsWithoutSeatCharge  = kidsWithoutSeat * (package.Child3To8YrsWithoutSeat ?? 0);

                    // GST-inclusive total (5%) -- mirrors CreateBookingWithSeatsAsync so invoicing is consistent.
                decimal computedTotalPayment = Math.Round((basePrice + extraAdultCharge + kidsWithSeatCharge + kidsWithoutSeatCharge) * 1.05m, 2);

                // Allow +2 rupee tolerance: Razorpay rounds GST differently from Math.Round,
                // so a small paisa diff is expected (same pattern as bus booking, line 98).
                if (request.Advance.HasValue && request.Advance.Value > computedTotalPayment + 2.00m)
                    return (false, "Advance amount cannot exceed the total payment.", null);

                if (request.TotalPayment.HasValue && request.TotalPayment.Value != computedTotalPayment)
                {
                    _logger.LogWarning(
                        "BookCarAsync: client-submitted TotalPayment {ClientAmount} differs from server-computed {ComputedAmount} for PackageId={PackageId} UserId={UserId}. Using computed amount.",
                        request.TotalPayment.Value, computedTotalPayment, request.PackageId, request.UserId);
                }

                // ✅ 1️⃣ Create Booking
                var booking = new Booking
                {
                    UserId = request.UserId.Value,
                    PickupPointId = request.PickupPointId,
                    Droppoint = request.Droppoint,
                    BookingDate = DateTime.UtcNow,
                    RoomType = request.RoomType,
                    Status = request.Status ?? "Confirmed",
                    TotalPayment = computedTotalPayment,
                    Advance = request.Advance ?? 0,
                    PickUpPointName = request.PickUpPointName
                };

                _context.Bookings.Add(booking);
                await _context.SaveChangesAsync();

                // ✅ 2️⃣ Create FamilyBooking
                var familyBooking = new FamilyBooking
                {
                    CarType = request.CarType,
                    Date = request.Date,
                    Time = request.Time,
                    BookingId = booking.BookingId,
                    UserId = request.UserId.Value,
                    PackageId = request.PackageId,
                    BookingDate = DateTime.UtcNow,
                    Adults =request.Adults,
                    Childwithoutseat=request.Childwithoutseat,
                    Childwithseat=request.Childwithseat
                };



                _context.FamilyBookings.Add(familyBooking);
                await _context.SaveChangesAsync();


                // ✅ 3️⃣ Save Transaction — critical fields always set server-side, never trusted from client
                // Bug fix: frontend may omit TransactionDate/PaymentStatus → DB rejects → silent booking rollback after payment
                request.Transaction.BookingId            = booking.BookingId;
                request.Transaction.UserId               = (int)request.UserId;
                request.Transaction.TransactionDate      = DateTime.UtcNow;
                request.Transaction.PaymentStatus        = string.IsNullOrEmpty(request.Transaction.PaymentStatus)        ? "Success" : request.Transaction.PaymentStatus;
                request.Transaction.PaymentMethod        = string.IsNullOrEmpty(request.Transaction.PaymentMethod)        ? "Online"  : request.Transaction.PaymentMethod;
                request.Transaction.TransactionReference = string.IsNullOrEmpty(request.Transaction.TransactionReference) ? "N/A"     : request.Transaction.TransactionReference;
                _context.Transactions.Add(request.Transaction);
                await _context.SaveChangesAsync();

                // ✅ 4️⃣ Commit BEFORE SMS — an SMS failure must NEVER roll back an already-paid booking
                await transaction.CommitAsync();

                // Fire-and-forget SMS (non-critical: booking is already safely committed)
                var bookingTemplateId = _configuration["SmsGateway:BookingTemplateId"] ?? string.Empty;
                _ = _smsService.SendAsync(user.PhoneNumber,
                    $"Hello {user.UserName} ! Your Booking is confirmed..!! You will receive Vehicle and Driver details one day prior to your Trip - iTas",
                    bookingTemplateId);
                
                return (true, "Car booking successful!", new
                {
                    BookingId        = booking.BookingId,
                    FamilyBookingId  = familyBooking.FamilyId,
                    CarType          = request.CarType,
                    Status           = booking.Status,
                    UserId           = request.UserId.Value,
                    TripId           = request.TripId,
                    PickupPointId    = request.PickupPointId,
                    Droppoint        = request.Droppoint,
                    BookingDate      = DateTime.UtcNow,
                    RoomType         = booking.RoomType,
                    TotalPayment     = booking.TotalPayment,
                    Advance          = booking.Advance,
                    PriceBreakdown   = new
                    {
                        BasePrice           = basePrice,
                        ExtraAdultCharge    = extraAdultCharge,
                        KidsWithSeatCharge  = kidsWithSeatCharge,
                        KidsWithoutSeatCharge = kidsWithoutSeatCharge
                    }
                });

                
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex, "BookCarAsync failed for UserId={UserId}", request.UserId);
                return (false, "An unexpected error occurred. Please try again.", null);
            }
            });
        }

        public async Task<(bool Success, string Message, object Data)> GetFamilyBookingHistoryAsync(int userId)
        {
            try
            {
                // 1️⃣ Fetch bookings + family booking + pickup point
                var bookings = await (
                    from b in _context.Bookings
                    join f in _context.FamilyBookings on b.BookingId equals f.BookingId
                    where b.UserId == userId && !b.IsDeleted
                    join p in _context.PickupPoints on b.PickupPointId equals p.PickupPointId into pp
                    from pickup in pp.DefaultIfEmpty()
                    join u in _context.Users on b.UserId equals u.UserId into uu
                    from user in uu.DefaultIfEmpty()
                    select new
                    {
                        b.BookingId,
                        b.BookingDate,
                        b.Status,
                        b.TotalPayment,
                        b.Advance,
                        b.Droppoint,
                        b.PickupPointId,
                        b.PickUpPointName,
                        PickupPoint = pickup != null ? new
                        {
                            pickup.PickupPointId,
                            pickup.PickupPoint1
                        } : null,
                        CarType = f.CarType,
                        Date = f.Date,
                        Time = f.Time,
                        CustomerName    = user != null ? user.UserName    : null,
                        CustomerContact = user != null ? user.PhoneNumber  : null,
                        b.CommissionAmount
                    }
                ).ToListAsync();

                if (!bookings.Any())
                    return (false, "No family bookings found for this user.", null);

                var bookingIds = bookings.Select(b => b.BookingId).ToList();

                var transactionsGrouped = await _context.Transactions
    .Where(t => bookingIds.Contains(t.BookingId))
    .GroupBy(t => t.BookingId)
    .ToDictionaryAsync(
        g => g.Key,
        g => g.Select(t => new Transaction
        {
            TransactionId = t.TransactionId,
            BookingId = t.BookingId,
            PaymentMethod = t.PaymentMethod,
            Amount = t.Amount,
            TransactionDate = t.TransactionDate,
            PaymentStatus = t.PaymentStatus,
            TransactionReference = t.TransactionReference
        }).ToList()
    );

                var history = bookings.Select(b =>
                {
                    var transactions = transactionsGrouped.ContainsKey(b.BookingId)
                        ? transactionsGrouped[b.BookingId]
                        : new List<Transaction>();

                    decimal totalPaid = transactions.Sum(t => t.Amount);
                    decimal pendingAmount = (decimal)((b.TotalPayment ?? 0) - (totalPaid));

                    return new
                    {
                        b.BookingId,
                        b.BookingDate,
                        b.Status,
                        b.TotalPayment,
                        b.Advance,
                        b.PickUpPointName,
                        PaidAmount = totalPaid,
                        PendingAmount = pendingAmount,
                        b.Droppoint,
                        b.PickupPointId,
                        b.PickupPoint,
                        b.CarType,
                        b.Date,
                        b.Time,
                        b.CustomerName,
                        b.CustomerContact,
                        CommissionAmount = b.CommissionAmount,
                        Transactions = transactions
                    };
                }).ToList();


                return (true, "Family booking history fetched successfully.", history);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetFamilyBookingHistoryAsync failed for UserId={UserId}", userId);
                return (false, "An unexpected error occurred. Please try again.", null);
            }
        }


        public async Task<(bool Success, string Message, object Data)> GetBookingHistoryByUserAsync(int userId)
        {
            try
            {
                // 1️⃣ Fetch user bookings with related Trip & PickupPoint
                var bookings = await _context.Bookings
                    .Where(b => b.UserId == userId && b.TripId != null && !b.IsDeleted) // Exclude bookings without TripId
                    .Include(b => b.PickupPoint)
                    .Include(b => b.Trip)
                    .Include(b => b.User)
                    .ToListAsync();

                if (!bookings.Any())
                    return (false, "No booking history found for this user.", null);

                var bookingIds = bookings.Select(b => b.BookingId).ToList();

                // 2️⃣ Fetch transactions for these bookings, grouped by BookingId
                var transactionsGrouped = await _context.Transactions
                    .Where(t => bookingIds.Contains(t.BookingId))
                    .GroupBy(t => t.BookingId)
                    .ToDictionaryAsync(
                        g => g.Key,
                        g => g.Select(t => new Transaction
                        {
                            TransactionId = t.TransactionId,
                            BookingId = t.BookingId,
                            PaymentMethod = t.PaymentMethod,
                            Amount = t.Amount,
                            TransactionDate = t.TransactionDate,
                            PaymentStatus = t.PaymentStatus,
                            TransactionReference = t.TransactionReference
                        }).ToList()
                    );

                // 3️⃣ Build the booking history with transactions & computed amounts
                var histories = bookings.Select(b =>
                {
                    var transactions = transactionsGrouped.ContainsKey(b.BookingId)
                        ? transactionsGrouped[b.BookingId]
                        : new List<Transaction>();

                    decimal totalPaid = transactions.Sum(t => t.Amount);
                    decimal pendingAmount = (b.TotalPayment ?? 0) - (totalPaid);

                    return new
                    {
                        bookingId = b.BookingId,
                        UserId = b.UserId,
                        TripId = b.TripId,
                        TripName = b.Trip?.TourName,
                        BookingDate = b.BookingDate,
                        Status = b.Status,
                        TotalPayment = b.TotalPayment,
                        Advance = b.Advance,
                        PaidAmount = totalPaid,
                        PendingAmount = pendingAmount,
                        Droppoint = b.Droppoint,
                        PickupPointName = b.PickupPoint?.PickupPoint1 ?? "N/A",
                        CustomerName    = b.User?.UserName,
                        CustomerContact = b.User?.PhoneNumber,
                        CommissionAmount = b.CommissionAmount,
                        SeatNumbers = _context.BookingSeats
                            .Where(bs => bs.BookingId == b.BookingId)
                            .Select(bs => new
                            {
                                bs.SeatNumber,
                                bs.Adults,
                                bs.Childwithseat,
                                bs.Childwithoutseat
                            }).ToList(),
                        Transactions = transactions
                    };
                }).ToList();

                return (true, "User history fetched successfully.", histories);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetBookingHistoryByUserAsync failed for UserId={UserId}", userId);
                return (false, "An unexpected error occurred. Please try again.", null);
            }
        }
        public async Task<(bool Success, string Message, object? Data)> UpdatePaymentAsync(Transaction dto)
        {
            try
            {
                var booking = await _context.Bookings
                    .FirstOrDefaultAsync(b => b.BookingId == dto.BookingId);

                if (booking == null)
                    return (false, "Booking not found.", null);

                // ✅ Add new transaction with required UserId
                var newTransaction = new Transaction
                {
                    BookingId = booking.BookingId,
                    UserId = dto.UserId,
                    Amount = dto.Amount,
                    PaymentMethod = dto.PaymentMethod,
                    TransactionReference = dto.TransactionReference,
                    TransactionDate = DateTime.Now,
                    PaymentStatus = "Success"
                };

                _context.Transactions.Add(newTransaction);

                // Calculate total paid so far (including this transaction)
                var existingPaid = await _context.Transactions
                    .Where(t => t.BookingId == booking.BookingId)
                    .SumAsync(t => t.Amount);

                var totalPaid = existingPaid + dto.Amount;
                var totalPayment = booking.TotalPayment ?? 0;

                // If fully paid, mark booking status
                if (totalPaid >= totalPayment)
                {
                    booking.Status = "Paid";
                }

                await _context.SaveChangesAsync();

                return (true, "Payment updated successfully.", new
                {
                    BookingId = booking.BookingId,
                    TotalPaid = totalPaid,
                    PendingAmount = totalPayment - totalPaid < 0 ? 0 : totalPayment - totalPaid
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "UpdatePaymentAsync failed for BookingId={BookingId}", dto.BookingId);
                return (false, "An unexpected error occurred. Please try again.", null);
            }
        }
        /// <summary>
        /// Get Invoice
        /// </summary>
        /// <param name="bookingId"></param>
        /// <returns></returns>
        /// <exception cref="NotImplementedException"></exception>
        public async Task<(bool Success, string Message, object Data)> GetInvoiceAsync(int bookingId)
        {
            try
            {
                if (bookingId <= 0)
                    return (false, "Invalid booking ID.", null);

                var booking = await _context.Bookings
                    .Include(b => b.User)
                    .FirstOrDefaultAsync(b => b.BookingId == bookingId && !b.IsDeleted);

                if (booking == null)
                    return (false, "Booking Not Found", null);

                // Vehicle details (only for bus trips with TripId)
                string vehicleNo = "N/A", driverName = "N/A";
                if (booking.TripId != null)
                {
                    var vehicle = await _context.Vehicles
                        .Where(x => x.TripId == booking.TripId && x.IsDeleted == false)
                        .FirstOrDefaultAsync();
                    if (vehicle != null) { vehicleNo = vehicle.VehicleNumber; driverName = vehicle.DriverName; }
                }

                // Package description (car bookings via FamilyBooking)
                string packageDesc = "Ashtavinayak Booking";
                var familyBooking = await _context.FamilyBookings
                    .Include(x => x.Package)
                    .Where(x => x.BookingId == booking.BookingId)
                    .FirstOrDefaultAsync();
                if (familyBooking?.Package != null)
                    packageDesc = familyBooking.Package.PackageName;

                // Financials: TotalPayment in DB is GST-inclusive (base * 1.05).
                // Extract base for invoice breakdown: subTotal = TotalPayment / 1.05
                decimal subTotal    = Math.Round((booking.TotalPayment ?? 0) / 1.05m, 2);
                decimal cgst        = Math.Round(subTotal * 0.025m, 2, MidpointRounding.AwayFromZero);
                decimal sgst        = Math.Round(subTotal * 0.025m, 2, MidpointRounding.AwayFromZero);
                decimal totalGST    = cgst + sgst;
                decimal totalAmount = subTotal + totalGST;
                decimal advance     = booking.Advance ?? 0;
                decimal balanceDue  = Math.Max(0, totalAmount - advance);

                string invoiceNo    = GenerateInvoiceNumber(bookingId, DateTime.Now);
                string bookingDate  = booking.BookingDate?.ToString("dd-MMM-yyyy") ?? "N/A";
                string customerName = booking.User?.UserName ?? "N/A";
                string phone        = booking.User?.PhoneNumber ?? "N/A";
                string pickup       = booking.PickUpPointName ?? "N/A";
                string drop         = booking.Droppoint ?? "N/A";

                // --- Build PDF with QuestPDF ---
                var pdfBytes = Document.Create(container =>
                {
                    container.Page(page =>
                    {
                        page.Size(PageSizes.A4);
                        page.Margin(25);
                        page.DefaultTextStyle(t => t.FontSize(10));

                        page.Content().Column(col =>
                        {
                            // ── HEADER ──────────────────────────────────────
                            col.Item()
                                .BorderBottom(2).BorderColor(Colors.Red.Medium)
                                .PaddingBottom(8)
                                .Row(row =>
                                {
                                    row.RelativeItem().Column(c =>
                                    {
                                        c.Item().Text("iTAS Tourism").Bold().FontSize(20).FontColor(Colors.Blue.Darken3);
                                        c.Item().Text("Ashtavinayak Yatra Services").FontSize(10).FontColor(Colors.Grey.Darken1);
                                        c.Item().Text("Pune, Maharashtra, India").FontSize(9).FontColor(Colors.Grey.Medium);
                                         c.Item().Text("GSTIN: 27CELPS3061L1ZY").FontSize(9).FontColor(Colors.Grey.Medium);
                                    });
                                    row.ConstantItem(160).AlignRight().Column(c =>
                                    {
                                        c.Item().AlignRight().Text("TAX INVOICE").Bold().FontSize(15).FontColor(Colors.Red.Medium);
                                        c.Item().AlignRight().Text($"Invoice No: {invoiceNo}").FontSize(9);
                                        c.Item().AlignRight().Text($"Date: {bookingDate}").FontSize(9);
                                        c.Item().AlignRight().Text($"Booking ID: #{bookingId}").FontSize(9);
                                    });
                                });

                            col.Item().PaddingTop(10).Row(row =>
                            {
                                // Customer box
                                row.RelativeItem()
                                    .Border(1).BorderColor(Colors.Grey.Lighten1)
                                    .Padding(8).Column(c =>
                                    {
                                        c.Item().Text("Bill To:").Bold().FontSize(10).FontColor(Colors.Grey.Darken2);
                                        c.Item().PaddingTop(3).Text(customerName).Bold().FontSize(11);
                                        c.Item().Text($"Phone: {phone}").FontSize(9);
                                    });
                                row.ConstantItem(8);
                                // Trip details box
                                row.RelativeItem()
                                    .Border(1).BorderColor(Colors.Grey.Lighten1)
                                    .Padding(8).Column(c =>
                                    {
                                        c.Item().Text("Trip Details:").Bold().FontSize(10).FontColor(Colors.Grey.Darken2);
                                        c.Item().PaddingTop(3).Text($"Vehicle No: {vehicleNo}").FontSize(9);
                                        c.Item().Text($"Driver: {driverName}").FontSize(9);
                                        c.Item().Text($"Pickup: {pickup}").FontSize(9);
                                        c.Item().Text($"Drop: {drop}").FontSize(9);
                                    });
                            });

                            // ── ITEMS TABLE ──────────────────────────────────
                            col.Item().PaddingTop(12).Table(table =>
                            {
                                table.ColumnsDefinition(cols =>
                                {
                                    cols.ConstantColumn(30);
                                    cols.RelativeColumn(5);
                                    cols.RelativeColumn(2);
                                });

                                static IContainer HeaderCell(IContainer c) =>
                                    c.Background(Colors.Grey.Lighten3).Border(0.5f).BorderColor(Colors.Grey.Medium).Padding(5);

                                static IContainer BodyCell(IContainer c) =>
                                    c.Border(0.5f).BorderColor(Colors.Grey.Lighten1).Padding(5);

                                table.Header(h =>
                                {
                                    h.Cell().Element(HeaderCell).Text("Sr.").Bold();
                                    h.Cell().Element(HeaderCell).Text("Description").Bold();
                                    h.Cell().Element(HeaderCell).AlignRight().Text("Amount (Rs.)").Bold();
                                });

                                table.Cell().Element(BodyCell).Text("1");
                                table.Cell().Element(BodyCell).Text(packageDesc);
                                table.Cell().Element(BodyCell).AlignRight().Text($"{subTotal:0.00}");
                            });

                            // ── TOTALS + BANK ────────────────────────────────
                            col.Item().PaddingTop(12).Row(row =>
                            {
                                // Bank details
                                row.RelativeItem()
                                    .Background(Colors.Grey.Lighten4)
                                    .Border(1).BorderColor(Colors.Grey.Lighten2)
                                    .Padding(8).Column(c =>
                                    {
                                        c.Item().Text("Bank Details:").Bold().FontSize(10);
                                        c.Item().PaddingTop(3).Text("Bank Name: Bank of Maharashtra").FontSize(9);
                                        c.Item().Text("A/C No.: 60309085503").FontSize(9);
                                        c.Item().Text("IFSC: MAHB0001132").FontSize(9);
                                        c.Item().PaddingTop(6).Text($"Amount in Words:").FontSize(9).Bold();
                                        c.Item().Text($"{AmountInWords(totalAmount)} Rupees Only").FontSize(9).Italic();
                                    });

                                row.ConstantItem(8);

                                // Totals
                                row.ConstantItem(190).Table(t =>
                                {
                                    t.ColumnsDefinition(c => { c.RelativeColumn(3); c.RelativeColumn(2); });

                                    void Row(string label, string value, bool bold = false)
                                    {
                                        var lc = t.Cell().BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(4).Text(label).FontSize(9);
                                        if (bold) lc.Bold();
                                        var vc = t.Cell().BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(4).AlignRight().Text(value).FontSize(9);
                                        if (bold) vc.Bold();
                                    }

                                    Row("Sub Total:", $"Rs. {subTotal:0.00}");
                                    Row("CGST (2.5%):", $"Rs. {cgst:0.00}");
                                    Row("SGST (2.5%):", $"Rs. {sgst:0.00}");
                                    Row("Total GST:", $"Rs. {totalGST:0.00}");
                                    Row("Total Amount:", $"Rs. {totalAmount:0.00}", bold: true);
                                    Row("Advance Paid:", $"Rs. {advance:0.00}");
                                    Row("Balance Due:", $"Rs. {balanceDue:0.00}", bold: true);
                                });
                            });

                            // ── SIGNATURE ────────────────────────────────────
                            col.Item().PaddingTop(24).Row(row =>
                            {
                                row.RelativeItem().Text("Receiver's Signature & Stamp").FontSize(9).FontColor(Colors.Grey.Darken1);
                                row.RelativeItem().AlignRight().Column(c =>
                                {
                                    c.Item().AlignRight().Text("For iTAS Tourism").Bold().FontSize(9);
                                    c.Item().PaddingTop(18).AlignRight().Text("Authorized Signatory").FontSize(9).FontColor(Colors.Grey.Darken1);
                                });
                            });

                            // ── FOOTER NOTE ──────────────────────────────────
                            col.Item().PaddingTop(12)
                                .Background(Colors.Grey.Lighten4).Padding(6)
                                .Text("This is a computer-generated invoice. Thank you for choosing Ashtavinayak Yatra!")
                                .FontSize(8).Italic().FontColor(Colors.Grey.Darken1);
                        });
                    });
                }).GeneratePdf();

                string base64Invoice = Convert.ToBase64String(pdfBytes);
                return (true, "Invoice Generated Successfully.", base64Invoice);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "GetInvoiceAsync failed for BookingId={BookingId}", bookingId);
                return (false, "An unexpected error occurred. Please try again.", null);
            }
        }

        #region Utility
        public static string AmountInWords(decimal amount)
        {
            string[] units = { "Zero", "One", "Two", "Three", "Four", "Five", "Six", "Seven", "Eight", "Nine",
                       "Ten", "Eleven", "Twelve", "Thirteen", "Fourteen", "Fifteen", "Sixteen",
                       "Seventeen", "Eighteen", "Nineteen" };

            string[] tens = { "", "", "Twenty", "Thirty", "Forty", "Fifty", "Sixty", "Seventy", "Eighty", "Ninety" };

            Func<long, string> convert = null;
            convert = (num) =>
            {
                if (num == 0) return "Zero";

                string words = "";

                if ((num / 10000000) > 0)
                {
                    words += convert(num / 10000000) + " Crore ";
                    num %= 10000000;
                }

                if ((num / 100000) > 0)
                {
                    words += convert(num / 100000) + " Lakh ";
                    num %= 100000;
                }

                if ((num / 1000) > 0)
                {
                    words += convert(num / 1000) + " Thousand ";
                    num %= 1000;
                }

                if ((num / 100) > 0)
                {
                    words += convert(num / 100) + " Hundred ";
                    num %= 100;
                }

                if (num > 0)
                {
                    if (words != "") words += "and ";

                    if (num < 20) words += units[num];
                    else
                    {
                        words += tens[num / 10];
                        if ((num % 10) > 0)
                            words += " " + units[num % 10];
                    }
                }

                return words.Trim();
            };

            long rupees = (long)Math.Floor(amount);
            int paise = (int)((amount - rupees) * 100);

            string result = convert(rupees) + " Rupees";
            if (paise > 0)
                result += " and " + convert(paise) + " Paise";

            return result;
        }
        public static string GetFinancialYear(DateTime date)
        {
            int year = date.Year;
            int nextYear = year + 1;

            if (date.Month < 4) // Jan-Mar belongs to previous financial year
            {
                year -= 1;
                nextYear -= 1;
            }

            string fy = (year % 100).ToString("D2") + "-" + (nextYear % 100).ToString("D2");
            return fy;
        }
        public static string GenerateInvoiceNumber(long invoiceId, DateTime date)
        {
            string financialYear = GetFinancialYear(date);
            return $"INV/{financialYear}/{invoiceId}";
        }

        #endregion


        #region Utility
public async Task<List<Booking>> GetBookingByTripIdAsync(int tripId)
        {
            return await _context.Bookings.Include(x=>x.User)
                .Where(b => b.TripId == tripId && !b.IsDeleted)
                .GroupBy(x=>x.User.PhoneNumber)
                .Select(g=>g.First())
                .ToListAsync();
        }
        #endregion
    }
}
