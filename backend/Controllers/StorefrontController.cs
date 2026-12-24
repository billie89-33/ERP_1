using JamineERP.Backend.Data;
using JamineERP.Backend.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace JamineERP.Backend.Controllers;

public class StorefrontCheckoutDto
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Phone { get; set; } = string.Empty;
    public string Address { get; set; } = string.Empty;
    public List<StorefrontCheckoutItemDto> Items { get; set; } = new();
}

public class StorefrontCheckoutItemDto
{
    public Guid ProductId { get; set; }
    public int Quantity { get; set; }
}

[Route("api/[controller]")]
[ApiController]
[AllowAnonymous] // Anyone can checkout on the storefront
public class StorefrontController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly JamineERP.Backend.Services.IGeminiAiService _aiService;

    public StorefrontController(AppDbContext context, JamineERP.Backend.Services.IGeminiAiService aiService)
    {
        _context = context;
        _aiService = aiService;
    }

    [HttpPost("checkout")]
    public async Task<IActionResult> Checkout(StorefrontCheckoutDto dto)
    {
        if (dto.Items == null || !dto.Items.Any())
            return BadRequest(new { message = "Cart is empty." });

        using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            // 1. Create or Find existing Customer (B2C) so repeat purchases work cleanly
            var emailNorm = (dto.Email ?? string.Empty).Trim();
            var companyName = $"{(dto.FirstName ?? string.Empty).Trim()} {(dto.LastName ?? string.Empty).Trim()} ({emailNorm})".Trim();

            var customer = await _context.Customers.FirstOrDefaultAsync(c =>
                (c.TaxId != null && c.TaxId.ToLower() == emailNorm.ToLower()) ||
                c.CompanyName.ToLower() == companyName.ToLower());

            if (customer == null)
            {
                customer = new Customer
                {
                    CompanyName = companyName,
                    TaxId = emailNorm, // Store email here
                    Phone = dto.Phone,
                    Address = dto.Address,
                    CreditTermDays = 0,
                    CreditLimit = 0
                };
                _context.Customers.Add(customer);
                await _context.SaveChangesAsync();
            }
            else
            {
                customer.IsDeleted = false;
                customer.Address = dto.Address;
                customer.Phone = dto.Phone;
                if (string.IsNullOrWhiteSpace(customer.TaxId))
                {
                    customer.TaxId = emailNorm;
                }

                var nameTaken = await _context.Customers.AnyAsync(c =>
                    c.Id != customer.Id && c.CompanyName.ToLower() == companyName.ToLower());
                if (!nameTaken)
                {
                    customer.CompanyName = companyName;
                }
            }

            // 2. Generate SO Number
            var today = DateTime.UtcNow;
            var soCount = await _context.SalesOrders.CountAsync(so => so.OrderDate.Date == today.Date);
            var orderNumber = $"WEB{today:yyyyMMdd}-{soCount + 1:D3}";

            // We need a system user to associate as "CreatedBy" for web orders
            var systemUser = await _context.Users.FirstOrDefaultAsync(u => u.Role == "Admin") ?? await _context.Users.FirstOrDefaultAsync();
            if (systemUser == null)
                throw new Exception("System user not found.");

            var so = new SalesOrder
            {
                OrderNumber = orderNumber,
                OrderDate = today,
                Status = "Pending", // B2C orders start as Pending, awaiting payment or packing
                CustomerId = customer.Id,
                CreatedByUserId = systemUser.Id,
                TotalAmount = 0, // Will calculate below
                OrderChannel = "Web",
                ExpiresAt = today.AddMinutes(10)
            };

            decimal totalAmount = 0;

            foreach (var item in dto.Items)
            {
                var product = await _context.Products.FindAsync(item.ProductId);
                if (product == null)
                    throw new Exception($"Product ID: {item.ProductId} not found.");

                // Check Available Stock (OnHand - Reserved)
                var available = product.OnHandQuantity - product.ReservedQuantity;
                if (available < item.Quantity)
                    throw new Exception($"Product '{product.Name}' does not have enough stock (Available: {available}, Requested: {item.Quantity}).");

                // Reserve the stock!
                product.ReservedQuantity += item.Quantity;

                // Use DB price, NEVER trust client price
                var unitPrice = product.Price;
                totalAmount += unitPrice * item.Quantity;

                so.SalesOrderItems.Add(new SalesOrderItem
                {
                    ProductId = item.ProductId,
                    Quantity = item.Quantity,
                    UnitPrice = unitPrice
                });
            }

            so.TotalAmount = totalAmount;

            _context.SalesOrders.Add(so);
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            await _aiService.TryEmbedSalesOrderAsync(_context, so.Id);
            await _aiService.TryEmbedCustomerAsync(_context, customer.Id);

            return Ok(new { 
                message = "Checkout successful! Your order has been placed.", 
                orderId = so.Id,
                orderNumber = so.OrderNumber,
                totalAmount = so.TotalAmount,
                expiresAt = so.ExpiresAt
            });
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync();
            return BadRequest(new { message = "Checkout failed.", error = ex.InnerException?.Message ?? ex.Message });
        }
    }

    [Authorize]
    [HttpGet("my-orders")]
    public async Task<IActionResult> GetMyOrders()
    {
        var userIdString = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.FindFirst(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Sub)?.Value;
        var username = User.Identity?.Name;
        
        Guid.TryParse(userIdString, out var userId);

        var customer = await _context.Customers.FirstOrDefaultAsync(c => c.UserId == userId) 
            ?? await _context.Customers.FirstOrDefaultAsync(c => c.TaxId == username);

        if (customer == null) return Ok(new List<object>());

        var orders = await _context.SalesOrders
            .Where(so => so.CustomerId == customer.Id && !so.IsDeleted)
            .OrderByDescending(so => so.OrderDate)
            .Select(so => new
            {
                so.Id,
                so.OrderNumber,
                so.OrderDate,
                so.Status,
                so.PaymentStatus,
                so.TotalAmount,
                so.ExpiresAt
            })
            .ToListAsync();

        return Ok(orders);
    }

    [Authorize]
    [HttpGet("orders/{id}")]
    public async Task<IActionResult> GetOrderDetails(Guid id)
    {
        var order = await _context.SalesOrders
            .Include(so => so.Customer)
            .Include(so => so.SalesOrderItems)
                .ThenInclude(i => i.Product)
            .FirstOrDefaultAsync(so => so.Id == id && !so.IsDeleted);

        if (order == null) return NotFound();

        return Ok(new
        {
            order.Id,
            order.OrderNumber,
            order.OrderDate,
            order.Status,
            order.PaymentStatus,
            order.PaymentSlipUrl,
            order.TotalAmount,
            order.ExpiresAt,
            ShippingAddress = order.Customer.Address,
            CustomerName = order.Customer.CompanyName,
            Items = order.SalesOrderItems.Select(i => new
            {
                i.ProductId,
                ProductName = i.Product.Name,
                ProductImageUrl = i.Product.Image.Url,
                i.Quantity,
                i.UnitPrice
            })
        });
    }

    public class UploadSlipDto
    {
        public string Base64Image { get; set; } = string.Empty;
    }

    [Authorize]
    [HttpPost("orders/{id}/upload-slip")]
    public async Task<IActionResult> UploadSlip(Guid id, [FromBody] UploadSlipDto dto)
    {
        var order = await _context.SalesOrders
            .FirstOrDefaultAsync(so => so.Id == id && !so.IsDeleted);

        if (order == null) return NotFound();

        if (order.Status == "Cancelled")
            return BadRequest(new { message = "Order has been cancelled." });

        if (order.ExpiresAt.HasValue && DateTime.UtcNow > order.ExpiresAt.Value)
        {
            return BadRequest(new { message = "Order has expired. Please create a new order." });
        }

        if (string.IsNullOrEmpty(dto.Base64Image))
            return BadRequest(new { message = "Image is required." });

        order.PaymentSlipUrl = dto.Base64Image;
        order.PaymentStatus = "Checking";

        await _context.SaveChangesAsync();
        await _aiService.TryEmbedSalesOrderAsync(_context, order.Id);
        return Ok(new { message = "Slip uploaded successfully." });
    }
}
