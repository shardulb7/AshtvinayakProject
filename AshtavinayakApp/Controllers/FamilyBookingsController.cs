using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using AshtavinayakAPP.Models;
using AshtavinayakAPP.Services.SmsService;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AshtavinayakAPP.Controllers
{
    public class FamilyBookingsController : Controller
    {
        private readonly AshtvinayakTravelContext _context;
        private readonly ISmsService _smsService;
        private readonly IConfiguration _configuration;

        public FamilyBookingsController(
            AshtvinayakTravelContext context,
            ISmsService smsService,
            IConfiguration configuration)
        {
            _context       = context;
            _smsService    = smsService;
            _configuration = configuration;
        }

        // GET: FamilyBookings

        public override void OnActionExecuting(ActionExecutingContext context)
        {
            var userSession = context.HttpContext.Session.GetString("User");
            if (string.IsNullOrEmpty(userSession))
            {
                // If no session exists, redirect to the login page
                context.Result = new RedirectToActionResult("Login", "Home", null);
            }
            base.OnActionExecuting(context);
        }




        public async Task<IActionResult> Index(int page = 1)
        {
            int pageSize = 10;
            int totalRecords = await _context.FamilyBookings.Where(x => !x.IsDeleted).CountAsync();
            int totalPages = (int)Math.Ceiling((double)totalRecords / pageSize);

            var familyBookings = await _context.FamilyBookings
                .Include(x => x.User)
                .Include(x => x.Package)
                .Where(f => !f.IsDeleted)
                .OrderByDescending(f => f.FamilyId)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            // Join with Bookings table: BookCarAsync saves TotalPayment/Advance/PickUpPointName
            // into the Bookings table, not FamilyBooking -- so we pull them here for the panel.
            var bookingIds  = familyBookings.Select(f => f.BookingId).ToList();
            var bookingsMap = await _context.Bookings
                .Where(b => bookingIds.Contains(b.BookingId))
                .ToDictionaryAsync(b => b.BookingId);

            foreach (var fb in familyBookings)
            {
                if (bookingsMap.TryGetValue(fb.BookingId, out var booking))
                {
                    fb.TotalPayment = booking.TotalPayment;
                    fb.Advance      = booking.Advance;
                    fb.PickupPoint  = booking.PickUpPointName ?? booking.Droppoint;
                }
            }

            ViewData["TotalPages"]  = totalPages;
            ViewData["CurrentPage"] = page;

            return View(familyBookings);
        }


        // POST: FamilyBookings/SendSmsForCarBooking
        // Sends vehicle/driver details SMS to the customer of a specific car booking.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SendSmsForCarBooking(
            int familyId,
            string vehicleName,
            string vehicleNumber,
            string driverName,
            string driverContact)
        {
            var booking = await _context.FamilyBookings
                .Include(f => f.User)
                .FirstOrDefaultAsync(f => f.FamilyId == familyId);

            if (booking == null)
            {
                TempData["SmsError"] = "Booking not found.";
                return RedirectToAction(nameof(Index));
            }

            var phone    = booking.User?.PhoneNumber;
            var userName = booking.User?.UserName ?? "Customer";

            if (!string.IsNullOrWhiteSpace(phone))
            {
                var message = $"Hello {userName}, Vehicle and driver details for your trip are as below- Vehicle Reg No- {vehicleNumber} Driver Name - {driverName}-{driverContact} HAPPY JOURNEY..!! -iTas";
                var templateId = _configuration["SmsGateway:VehicleTemplateId"] ?? string.Empty;
                bool sent = await _smsService.SendAsync(phone, message, templateId);
                if (sent)
                    TempData["SmsSent"] = $"SMS sent to {userName} ({phone}).";
                else
                    TempData["SmsError"] = $"SMS failed to send to {userName} ({phone}). Please try again.";
            }
            else
            {
                TempData["SmsError"] = "Customer phone number not found.";
            }

            return RedirectToAction(nameof(Index));
        }

        // GET: FamilyBookings/Details/5
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var familyBooking = await _context.FamilyBookings
                .FirstOrDefaultAsync(m => m.FamilyId == id);
            if (familyBooking == null)
            {
                return NotFound();
            }

            return View(familyBooking);
        }

        // GET: FamilyBookings/Create
        public IActionResult Create()
        {
            ViewData["UserId"]    = new SelectList(_context.Users.Where(x => !x.IsDeleted), "UserId", "UserName");
            ViewData["PackageId"] = new SelectList(_context.Packages.Where(x => !x.IsDeleted), "PackageId", "PackageName");
            ViewBag.UserPhones    = _context.Users.Where(x => !x.IsDeleted)
                .ToDictionary(u => u.UserId, u => u.PhoneNumber ?? "");
            return View();
        }

        // POST: FamilyBookings/Create
        // To protect from overposting attacks, enable the specific properties you want to bind to.
        // For more details, see http://go.microsoft.com/fwlink/?LinkId=317598.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([Bind("FamilyId,CarType,Date,Time,BookingId,UserId,PackageId,BookingDate,Adults,Childwithseat,Childwithoutseat,PickupPoint,TotalPayment,Advance")] FamilyBooking familyBooking)
        {
            if (ModelState.IsValid)
            {
                try
                {
                    _context.Add(familyBooking);
                    await _context.SaveChangesAsync();
                    return RedirectToAction(nameof(Index));
                }
                catch (Exception ex)
                {
                    ModelState.AddModelError("", $"Save failed: {ex.InnerException?.Message ?? ex.Message}");
                }
            }
            else
            {
                // Log which fields are invalid (visible in Azure logs)
                var errors = ModelState.Where(x => x.Value.Errors.Any())
                    .Select(x => $"{x.Key}: {string.Join(", ", x.Value.Errors.Select(e => e.ErrorMessage))}");
                Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(
                    HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Logging.ILogger<FamilyBookingsController>>(),
                    "Car booking ModelState invalid: {Errors}", string.Join(" | ", errors));
            }
            ViewData["UserId"]    = new SelectList(_context.Users.Where(x => !x.IsDeleted), "UserId", "UserName");
            ViewData["PackageId"] = new SelectList(_context.Packages.Where(x => !x.IsDeleted), "PackageId", "PackageName");
            ViewBag.UserPhones    = _context.Users.Where(x => !x.IsDeleted).ToDictionary(u => u.UserId, u => u.PhoneNumber ?? "");
            return View(familyBooking);
        }

        // GET: FamilyBookings/Edit/5
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null) return NotFound();

            var familyBooking = await _context.FamilyBookings.FindAsync(id);
            if (familyBooking == null) return NotFound();

            ViewData["UserId"]    = new SelectList(_context.Users.Where(x => !x.IsDeleted), "UserId", "UserName", familyBooking.UserId);
            ViewData["PackageId"] = new SelectList(_context.Packages.Where(x => !x.IsDeleted), "PackageId", "PackageName", familyBooking.PackageId);
            return View(familyBooking);
        }

        // POST: FamilyBookings/Edit/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, [Bind("FamilyId,CarType,Date,Time,BookingId,UserId,PackageId,BookingDate,Adults,Childwithseat,Childwithoutseat,PickupPoint,TotalPayment,Advance,IsDeleted")] FamilyBooking familyBooking)
        {
            if (id != familyBooking.FamilyId) return NotFound();

            if (ModelState.IsValid)
            {
                try
                {
                    _context.Update(familyBooking);
                    await _context.SaveChangesAsync();
                }
                catch (Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException)
                {
                    if (!_context.FamilyBookings.Any(e => e.FamilyId == familyBooking.FamilyId))
                        return NotFound();
                    throw;
                }
                return RedirectToAction(nameof(Index));
            }
            ViewData["UserId"]    = new SelectList(_context.Users.Where(x => !x.IsDeleted), "UserId", "UserName", familyBooking.UserId);
            ViewData["PackageId"] = new SelectList(_context.Packages.Where(x => !x.IsDeleted), "PackageId", "PackageName", familyBooking.PackageId);
            return View(familyBooking);
        }



        // GET: FamilyBookings/Delete/5
        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var familyBooking = await _context.FamilyBookings
                .FirstOrDefaultAsync(m => m.FamilyId == id);
            if (familyBooking == null)
            {
                return NotFound();
            }

            return View(familyBooking);
        }

        // POST: FamilyBookings/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var familyBooking = await _context.FamilyBookings.FindAsync(id);
            if (familyBooking != null)
            {
                familyBooking.IsDeleted = true;
                _context.FamilyBookings.Update(familyBooking);
            }

            await _context.SaveChangesAsync();
            return RedirectToAction(nameof(Index));
        }

        private bool FamilyBookingExists(int id)
        {
            return _context.FamilyBookings.Any(e => e.FamilyId == id && !e.IsDeleted);
        }
    }
}
