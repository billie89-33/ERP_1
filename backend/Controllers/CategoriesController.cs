using JamineERP.Backend.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace JamineERP.Backend.Controllers;

[Route("api/[controller]")]
[ApiController]
[AllowAnonymous]
public class CategoriesController : ControllerBase
{
    private readonly AppDbContext _context;

    public CategoriesController(AppDbContext context)
    {
        _context = context;
    }

    [HttpGet]
    public async Task<IActionResult> GetCategories([FromQuery] bool hideEmpty = false)
    {
        var query = _context.Categories
            .Where(c => !c.IsDeleted);

        if (hideEmpty)
        {
            query = query.Where(c => _context.Products.Any(p => !p.IsDeleted && p.Status != null && p.Status.ToLower() == "active" && p.CategoryId == c.Id));
        }

        var categories = await query
            .OrderBy(c => c.Name)
            .Select(c => new { c.Id, c.Name })
            .ToListAsync();

        return Ok(categories);
    }
}
