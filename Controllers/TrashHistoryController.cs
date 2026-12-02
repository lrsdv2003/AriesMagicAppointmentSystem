using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AriesMagicAppointmentSystem.Controllers;

[Authorize(Roles = "Owner")]
public class TrashHistoryController : Controller
{
    [HttpGet]
    public IActionResult Index() => RedirectToAction("Index", "History", Request.Query
        .Where(item => item.Key is "Search" or "PaymentStatus" or "SortBy" or "Page")
        .ToDictionary(item => item.Key, item => item.Key == "SortBy" &&
            string.Equals(item.Value.ToString(), "oldest", StringComparison.OrdinalIgnoreCase)
            ? "Oldest" : item.Value.ToString()));

    [HttpGet]
    public IActionResult Details(int id) => RedirectToAction("Details", "History", new { id });
}
