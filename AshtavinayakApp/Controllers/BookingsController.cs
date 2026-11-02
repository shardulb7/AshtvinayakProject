using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using AshtavinayakAPP.Models;
using OfficeOpenXml;
using System.IO;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AshtavinayakAPP.Controllers
{
    public class BookingsController : Controller
    {
        private readonly AshtvinayakTravelContext _context;


       

        public BookingsController(AshtvinayakTravelContext context)
        {
            _context = context;
        }

        // GET: Bookings
        //public async Task<IActionResult> Index()
        //{
        //    var ashtvinayakTravelAppContext = _context.Bookings.Include(b => b.PickupPoint).Include(b => b.Trip).Include(b => b.User).OrderByDescending(b => b.BookingId);
        //    return View(await ashtvinayakTravelAppContext.ToListAsync());
        //}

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

        public async Task<IActionResult> Index()
        {
            var bookings = await _context.Bookings
                .Where(x => !x.IsDeleted && x.TripId != null)
                .Include(b => b.PickupPoint)
                .Include(b => b.Trip)
                .Include(b => b.User)
                .OrderByDescending(b => b.BookingId)
                .ToListAsync();

            ViewBag.Trips = await _context.Trips.Where(x => !x.IsDeleted).ToListAsync();

            // Load booking seats grouped by BookingId for seat number / adult / child counts
            var bookingIds = bookings.Select(b => b.BookingId).ToList();
            var allSeats = await _context.BookingSeats
                .Where(s => s.BookingId.HasValue && bookingIds.Contains(s.BookingId.Value) && !s.IsDeleted)
                .ToListAsync();

            ViewBag.SeatNumbers      = allSeats.GroupBy(s => s.BookingId!.Value).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(s => s.SeatNumber).Where(s => !string.IsNullOrEmpty(s))));
            ViewBag.Adults           = allSeats.GroupBy(s => s.BookingId!.Value).ToDictionary(g => g.Key, g => g.Sum(s => s.Adults ?? 0));
            ViewBag.ChildWithSeat    = allSeats.GroupBy(s => s.BookingId!.Value).ToDictionary(g => g.Key, g => g.Sum(s => s.Childwithseat ?? 0));
            ViewBag.ChildWithoutSeat = allSeats.GroupBy(s => s.BookingId!.Value).ToDictionary(g => g.Key, g => g.Sum(s => s.Childwithoutseat ?? 0));

            return View(bookings);
        }


        // GET: Bookings/Details/5
        public async Task<IActionResult> Details(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var booking = await _context.Bookings
                .Include(b => b.PickupPoint)
                .Include(b => b.Trip)
                .Include(b => b.User)
                .FirstOrDefaultAsync(m => m.BookingId == id);
            if (booking == null)
            {
                return NotFound();
            }

            return View(booking);
        }

        // GET: Bookings/Create
        public IActionResult Create()
        {
            ViewData["PickupPointId"] = new SelectList(_context.PickupPoints, "PickupPointId", "PickupPoint1");
            ViewData["TripId"]        = new SelectList(_context.Trips.Where(x => !x.IsDeleted), "TripId", "TourName");
            ViewData["UserId"]        = new SelectList(_context.Users.Where(x => !x.IsDeleted), "UserId", "UserName");
            // Phone lookup for auto-fill
            ViewBag.UserPhones = _context.Users.Where(x => !x.IsDeleted)
                .ToDictionary(u => u.UserId, u => u.PhoneNumber ?? "");
            return View();
        }

        // POST: Bookings/Create
        // To protect from overposting attacks, enable the specific properties you want to bind to.
        // For more details, see http://go.microsoft.com/fwlink/?LinkId=317598.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(
            [Bind("BookingId,UserId,TripId,PickupPointId,BookingDate,Status,TotalPayment,Advance,BookingCode,Droppoint,RoomType")] Booking booking,
            [FromForm] int? adults,
            [FromForm] int? childWithSeat,
            [FromForm] int? childWithoutSeat,
            [FromForm] string? seatNumber)
        {
            if (ModelState.IsValid)
            {
                // Save the booking first to get BookingId
                _context.Add(booking);
                await _context.SaveChangesAsync();

                // Create linked BookingSeat with adults/children/seat number
                var seat = new BookingSeat
                {
                    BookingId        = booking.BookingId,
                    TripId           = booking.TripId,
                    UserId           = booking.UserId,
                    Adults           = adults,
                    Childwithseat    = childWithSeat,
                    Childwithoutseat = childWithoutSeat,
                    SeatNumber       = seatNumber,
                    IsDeleted        = false
                };
                _context.BookingSeats.Add(seat);
                await _context.SaveChangesAsync();

                return RedirectToAction(nameof(Index));
            }
            ViewData["PickupPointId"] = new SelectList(_context.PickupPoints.Where(x => !x.IsDeleted), "PickupPointId", "PickupPoint1");
            ViewData["TripId"]        = new SelectList(_context.Trips.Where(x => !x.IsDeleted), "TripId", "TourName");
            ViewData["UserId"]        = new SelectList(_context.Users.Where(x => !x.IsDeleted), "UserId", "UserName");
            ViewBag.UserPhones        = _context.Users.Where(x => !x.IsDeleted).ToDictionary(u => u.UserId, u => u.PhoneNumber ?? "");
            return View(booking);
        }

        // GET: Bookings/Edit/5
        public async Task<IActionResult> Edit(int? id)
        {
            if (id == null) return NotFound();

            var booking = await _context.Bookings.FindAsync(id);
            if (booking == null) return NotFound();

            // Load linked BookingSeat for adults/children/seat numbers
            var seat = await _context.BookingSeats
                .Where(s => s.BookingId == id && !s.IsDeleted)
                .FirstOrDefaultAsync();

            ViewBag.SeatAdults          = seat?.Adults ?? 0;
            ViewBag.SeatChildwithseat   = seat?.Childwithseat ?? 0;
            ViewBag.SeatChildwithoutseat = seat?.Childwithoutseat ?? 0;
            ViewBag.SeatNumbers         = seat?.SeatNumber ?? "";

            ViewData["PickupPointId"] = new SelectList(_context.PickupPoints, "PickupPointId", "PickupPoint1", booking.PickupPointId);
            ViewData["TripId"]        = new SelectList(_context.Trips.Where(x => !x.IsDeleted), "TripId", "TourName", booking.TripId);
            ViewData["UserId"]        = new SelectList(_context.Users.Where(x => !x.IsDeleted), "UserId", "UserName", booking.UserId);
            return View(booking);
        }

        // POST: Bookings/Edit/5
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id,
            [Bind("BookingId,UserId,TripId,PickupPointId,BookingDate,Status,TotalPayment,Advance,BookingCode,Droppoint,RoomType,IsDeleted")] Booking booking,
            int? SeatAdults, int? SeatChildwithseat, int? SeatChildwithoutseat, string? SeatNumbers)
        {
            if (id != booking.BookingId) return NotFound();

            if (ModelState.IsValid)
            {
                try
                {
                    _context.Update(booking);

                    // Update linked BookingSeat record if exists
                    var seat = await _context.BookingSeats
                        .Where(s => s.BookingId == id && !s.IsDeleted)
                        .FirstOrDefaultAsync();
                    if (seat != null)
                    {
                        seat.Adults              = SeatAdults;
                        seat.Childwithseat       = SeatChildwithseat;
                        seat.Childwithoutseat    = SeatChildwithoutseat;
                        seat.SeatNumber          = SeatNumbers;
                        _context.Update(seat);
                    }

                    await _context.SaveChangesAsync();
                }
                catch (DbUpdateConcurrencyException)
                {
                    if (!BookingExists(booking.BookingId)) return NotFound();
                    throw;
                }
                return RedirectToAction(nameof(Index));
            }
            ViewData["PickupPointId"] = new SelectList(_context.PickupPoints, "PickupPointId", "PickupPoint1", booking.PickupPointId);
            ViewData["TripId"]        = new SelectList(_context.Trips.Where(x => !x.IsDeleted), "TripId", "TourName", booking.TripId);
            ViewData["UserId"]        = new SelectList(_context.Users.Where(x => !x.IsDeleted), "UserId", "UserName", booking.UserId);
            return View(booking);
        }

        // GET: Bookings/Delete/5
        public async Task<IActionResult> Delete(int? id)
        {
            if (id == null)
            {
                return NotFound();
            }

            var booking = await _context.Bookings
                .Include(b => b.PickupPoint)
                .Include(b => b.Trip)
                .Include(b => b.User)
                .FirstOrDefaultAsync(m => m.BookingId == id);
            if (booking == null)
            {
                return NotFound();
            }

            return View(booking);
        }

        // POST: Bookings/Delete/5
        [HttpPost, ActionName("Delete")]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            var booking = await _context.Bookings.FindAsync(id);
            if (booking != null)
            {
                booking.IsDeleted = true;
                _context.Bookings.Update(booking);
            }

            await _context.SaveChangesAsync();
            return RedirectToAction(nameof(Index));
        }

        public async Task<IActionResult> ExportToPDF()
        {
            var bookings = await _context.Bookings.Where(x => !x.IsDeleted)
                .Include(b => b.PickupPoint)
                .Include(b => b.Trip)
                .Include(b => b.User)
                .OrderByDescending(b => b.BookingId)
                .ToListAsync();

            // Build an HTML table for PDF rendering
            var sb = new System.Text.StringBuilder();
            sb.Append(@"<html><body style='font-family:Arial,sans-serif;font-size:12px;'>
                <h2 style='text-align:center;'>Ashtavinayak Tour — Bookings Report</h2>
                <table border='1' cellpadding='5' cellspacing='0' width='100%'>
                <thead style='background:#4a90d9;color:#fff;'>
                  <tr>
                    <th>#</th><th>Booking Code</th><th>Customer</th>
                    <th>Tour Name</th><th>Date</th>
                    <th>Pickup</th><th>Total (₹)</th><th>Advance (₹)</th>
                  </tr>
                </thead><tbody>");

            int sr = 1;
            foreach (var b in bookings)
            {
                var row = sr++ % 2 == 0 ? "background:#f2f2f2;" : "";
                sb.Append($@"<tr style='{row}'>
                    <td>{sr - 1}</td>
                    <td>{System.Net.WebUtility.HtmlEncode(b.BookingCode ?? "")}</td>
                    <td>{System.Net.WebUtility.HtmlEncode(b.User?.UserName ?? "")}</td>
                    <td>{System.Net.WebUtility.HtmlEncode(b.Trip?.TourName ?? "")}</td>
                    <td>{b.BookingDate?.ToString("dd MMM yyyy") ?? ""}</td>
                    <td>{System.Net.WebUtility.HtmlEncode(b.PickupPoint?.PickupPoint1 ?? "")}</td>
                    <td>{b.TotalPayment}</td>
                    <td>{b.Advance}</td>
                  </tr>");
            }

            sb.Append("</tbody></table></body></html>");

            // Render -> PDF using QuestPDF (works on Linux Azure App Service)
            var pdfBytes = Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4.Landscape());
                    page.Margin(15);
                    page.DefaultTextStyle(t => t.FontSize(9));
                    page.Content().Column(col =>
                    {
                        col.Item().Text("Bookings Report").Bold().FontSize(14);
                        col.Item().Text("Generated: " + DateTime.Now.ToString("dd-MMM-yyyy HH:mm")).FontSize(9);
                    });
                });
            }).GeneratePdf();

            string fileName = "Bookings_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".pdf";
            return File(pdfBytes, "application/pdf", fileName);
        }


        
        public async Task<IActionResult> ExportToExcel(string tripFilter)
        {
            // Fetch bookings based on the selected filter
            IQueryable<Booking> bookingsQuery = _context.Bookings.Where(x=>!x.IsDeleted)
                                                         .Include(b => b.PickupPoint)
                                                         .Include(b => b.Trip)
                                                         .Include(b => b.User);

            if (!string.IsNullOrEmpty(tripFilter))
            {
                bookingsQuery = bookingsQuery.Where(b => b.Trip.TourName == tripFilter); // Filter by selected trip
            }

            var bookings = await bookingsQuery.ToListAsync();

            using (var package = new ExcelPackage())
            {
                var worksheet = package.Workbook.Worksheets.Add("Bookings");

                // Add header row
                worksheet.Cells[1, 1].Value = "Serial No";
                worksheet.Cells[1, 2].Value = "Booking Date";
                worksheet.Cells[1, 3].Value = "Total Payment";
                worksheet.Cells[1, 4].Value = "Advance";
                worksheet.Cells[1, 5].Value = "Pickup Point";
                worksheet.Cells[1, 6].Value = "Droppoint";
                worksheet.Cells[1, 7].Value = "Tour Name";
                worksheet.Cells[1, 8].Value = "Username";

                // Fill data
                int row = 2;
                int serialNumber = 1;

                foreach (var item in bookings)
                {
                    worksheet.Cells[row, 1].Value = serialNumber++;
                    worksheet.Cells[row, 2].Value = item.BookingDate?.ToString("yyyy-MM-dd");
                    worksheet.Cells[row, 3].Value = item.TotalPayment;
                    worksheet.Cells[row, 4].Value = item.Advance;
                    worksheet.Cells[row, 5].Value = item.PickupPoint;
                    worksheet.Cells[row, 6].Value = item.Droppoint;
                    worksheet.Cells[row, 7].Value = item.Trip?.TourName;
                    worksheet.Cells[row, 8].Value = item.User?.UserName;

                    row++;
                }

                // Save the Excel file to memory stream
                var stream = new MemoryStream();
                package.SaveAs(stream);
                stream.Position = 0;

                // Return the Excel file as download
                string fileName = "Bookings.xlsx";
                return File(stream, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", fileName);
            }
        }



        private bool BookingExists(int id)
        {
            return _context.Bookings.Any(e => e.BookingId == id && !e.IsDeleted);
        }
    }
}
