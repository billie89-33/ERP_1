using JamineERP.Backend.Data;
using JamineERP.Backend.DTOs;
using JamineERP.Backend.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace JamineERP.Backend.Controllers;

[Route("api/[controller]")]
[ApiController]
[Authorize] // เปิดใช้งานจริง
public class ProductsController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly JamineERP.Backend.Services.IPhotoService _photoService;
    private readonly JamineERP.Backend.Services.IGeminiAiService _aiService;

    public ProductsController(
        AppDbContext context,
        JamineERP.Backend.Services.IPhotoService photoService,
        JamineERP.Backend.Services.IGeminiAiService aiService)
    {
        _context = context;
        _photoService = photoService;
        _aiService = aiService;
    }

    [HttpPatch("{id}/toggle-featured")]
    [Authorize(Roles = "Admin,Purchasing")]
    public async Task<IActionResult> ToggleFeatured(Guid id)
    {
        var product = await _context.Products.FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted);
        if (product == null)
            return NotFound(new { message = "Product not found" });

        product.IsFeatured = !product.IsFeatured;
        await _context.SaveChangesAsync();

        return Ok(new { message = "Product featured status toggled", isFeatured = product.IsFeatured });
    }

    [HttpGet("featured")]
    [AllowAnonymous]
    public async Task<IActionResult> GetFeaturedProducts()
    {
        var products = await _context.Products
            .Include(p => p.Category)
            .Where(p => !p.IsDeleted && p.Status.ToLower() == "active" && p.IsFeatured)
            .Take(12)
            .Select(p => new
            {
                p.Id,
                p.Name,
                p.Price,
                ImageUrl = p.Image != null ? p.Image.Url : null,
                CategoryName = p.Category.Name
            })
            .ToListAsync();

        return Ok(products);
    }

    // GET: api/Products (พร้อมระบบ Pagination และ Filters)
    [HttpGet]
    [AllowAnonymous]
    public async Task<IActionResult> GetProducts(
        [FromQuery] int page = 1, 
        [FromQuery] int limit = 10, 
        [FromQuery] string search = "",
        [FromQuery] string? categoryName = null,
        [FromQuery] decimal? minPrice = null,
        [FromQuery] decimal? maxPrice = null,
        [FromQuery] string[]? brands = null,
        [FromQuery] string? specs = null, // JSON string format: {"Resolution":["FHD"],"Color":["BLACK"]}
        [FromQuery] string? sortBy = null,
        [FromQuery] bool onlyActive = false)
    {
        var query = _context.Products
            .Include(p => p.Category)
            .Where(p => !p.IsDeleted)
            .AsQueryable();

        if (onlyActive)
        {
            query = query.Where(p => p.Status != null && p.Status.ToLower() == "active");
        }

        if (!string.IsNullOrEmpty(categoryName) && categoryName != "All")
        {
            query = query.Where(p => p.Category.Name.ToLower() == categoryName.ToLower());
        }

        if (minPrice.HasValue) query = query.Where(p => p.Price >= minPrice.Value);
        if (maxPrice.HasValue) query = query.Where(p => p.Price <= maxPrice.Value);

        // Fetch to memory for complex JSONB filtering (brands, dynamic specs, and multi-field smart search) without pulling Embedding vector
        var productsList = await query.AsNoTracking().OrderByDescending(p => p.Id).Select(p => new Product { Id = p.Id, Sku = p.Sku, Name = p.Name, Brand = p.Brand, ModelName = p.ModelName, Description = p.Description, Price = p.Price, Cost = p.Cost, OnHandQuantity = p.OnHandQuantity, ReservedQuantity = p.ReservedQuantity, Tags = p.Tags, Status = p.Status, IsFeatured = p.IsFeatured, SoldCount = p.SoldCount, ViewCount = p.ViewCount, Specifications = p.Specifications, CategoryId = p.CategoryId, Category = p.Category, Image = p.Image }).ToListAsync();

        // 0. Smart Multi-Field + Thai-English Keyword Search
        if (!string.IsNullOrWhiteSpace(search))
        {
            productsList = FilterProductsBySearch(productsList, search);
        }

        // 1. Filter Brands
        if (brands != null && brands.Any())
        {
            var brandSet = new HashSet<string>(brands.Select(b => b.ToLower()));
            productsList = productsList.Where(p => 
            {
                if (p.Specifications == null) return false;
                var root = p.Specifications.RootElement;
                if (!string.IsNullOrEmpty(p.Brand) && brandSet.Contains(p.Brand.ToLower())) return true;
                if (root.TryGetProperty("brand", out var b1)) return brandSet.Contains(b1.ToString().ToLower());
                if (root.TryGetProperty("Brands", out var b2)) return brandSet.Contains(b2.ToString().ToLower());
                return false;
            }).ToList();
        }

        // 2. Filter Dynamic Specs
        if (!string.IsNullOrEmpty(specs))
        {
            try 
            {
                var specFilters = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(specs);
                if (specFilters != null && specFilters.Any())
                {
                    productsList = productsList.Where(p => 
                    {
                        if (p.Specifications == null) return false;
                        var root = p.Specifications.RootElement;
                        
                        if (root.TryGetProperty("specifications", out var nestedSpecs) && nestedSpecs.ValueKind == JsonValueKind.Object)
                        {
                            root = nestedSpecs;
                        }
                        
                        // Must match ALL selected spec categories
                        foreach (var filter in specFilters)
                        {
                            var specKey = filter.Key;
                            var allowedValues = new HashSet<string>(filter.Value.Select(v => v.ToLower()));
                            
                            // Try to find the exact spec key ignoring case
                            var matchedProp = root.EnumerateObject().FirstOrDefault(prop => prop.Name.Equals(specKey, StringComparison.OrdinalIgnoreCase));
                            
                            if (matchedProp.Value.ValueKind == JsonValueKind.Undefined) return false; // Product doesn't have this spec
                            
                            var productSpecValue = matchedProp.Value.ToString().ToLower();
                            if (!allowedValues.Contains(productSpecValue)) return false;
                        }
                        return true;
                    }).ToList();
                }
            }
            catch { /* Ignore invalid JSON */ }
        }

        var sortedProducts = sortBy?.ToLowerInvariant() switch
        {
            "newest" => productsList.OrderByDescending(p => p.IsFeatured).ThenByDescending(p => p.Id).ToList(),
            "popular" => productsList
                .OrderByDescending(p => (p.OnHandQuantity - p.ReservedQuantity) > 0)
                .ThenByDescending(p => p.SoldCount)
                .ThenByDescending(p => p.ViewCount)
                .ThenByDescending(p => p.Id)
                .ToList(),
            "price_asc" => productsList.OrderBy(p => p.Price).ToList(),
            "price_desc" => productsList.OrderByDescending(p => p.Price).ToList(),
            _ => productsList
        };

        var total = sortedProducts.Count;
        var totalPages = (int)Math.Ceiling(total / (double)limit);

        var pagedProducts = sortedProducts
            .Skip((page - 1) * limit)
            .Take(limit)
            .Select(p => new ProductDto
            {
                Id = p.Id,
                Sku = p.Sku,
                Name = p.Name,
                Brand = p.Brand,
                ModelName = p.ModelName,
                Description = p.Description,
                Price = p.Price,
                Cost = p.Cost,
                OnHandQuantity = p.OnHandQuantity,
                ReservedQuantity = p.ReservedQuantity,
                AvailableQuantity = p.OnHandQuantity - p.ReservedQuantity,
                Tags = p.Tags,
                Status = p.Status,
                IsFeatured = p.IsFeatured,
                SoldCount = p.SoldCount,
                ViewCount = p.ViewCount,
                Specifications = p.Specifications != null ? JsonDocument.Parse(p.Specifications.RootElement.GetRawText()).RootElement : null,
                CategoryId = p.CategoryId,
                CategoryName = p.Category != null ? p.Category.Name : "N/A",
                Image = p.Image != null ? new ProductImageDto { Url = p.Image.Url, PublicId = p.Image.PublicId } : null
            }).ToList();

        return Ok(new
        {
            success = true,
            total,
            page,
            totalPages,
            data = pagedProducts
        });
    }

    // GET: api/Products/filters
    [HttpGet("filters")]
    [AllowAnonymous]
    public async Task<IActionResult> GetFilterOptions([FromQuery] string? categoryName = null)
    {
        var query = _context.Products.Where(p => !p.IsDeleted);

        if (!string.IsNullOrEmpty(categoryName) && categoryName != "All")
        {
            query = query.Where(p => p.Category.Name.ToLower() == categoryName.ToLower());
        }

        var products = await query.Select(p => new { p.Price, p.Specifications }).ToListAsync();

        if (!products.Any())
        {
            return Ok(new
            {
                Brands = new List<string>(),
                AvailableSpecs = new Dictionary<string, List<string>>(),
                MinPrice = 0,
                MaxPrice = 0
            });
        }

        var brands = new HashSet<string>();
        var specsMap = new Dictionary<string, HashSet<string>>();
        decimal minPrice = products.Min(p => p.Price);
        decimal maxPrice = products.Max(p => p.Price);

        foreach (var p in products)
        {
            if (p.Specifications != null)
            {
                var specRoot = p.Specifications.RootElement;
                
                // บางสินค้าที่ Migrate มามี object ซ้อนอยู่ข้างในชื่อ specifications
                if (specRoot.TryGetProperty("specifications", out var nestedSpecs) && nestedSpecs.ValueKind == JsonValueKind.Object)
                {
                    specRoot = nestedSpecs;
                }
                
                foreach (var prop in specRoot.EnumerateObject())
                {
                    string key = prop.Name;
                    
                    // Skip internal fields or large objects
                    var ignoredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) 
                    { 
                        "__v", "tags", "brand", "brands", "image", "status", "createdAt", "updatedAt", 
                        "category", "description", "modelName", "isFeatured", "soldCount", "viewCount" 
                    };

                    if (key.StartsWith("_") || ignoredKeys.Contains(key) || prop.Value.ValueKind == JsonValueKind.Object || prop.Value.ValueKind == JsonValueKind.Array)
                        continue;

                    string value = prop.Value.ToString();
                    if (string.IsNullOrWhiteSpace(value)) continue;

                    if (key.ToLower() == "brand" || key.ToLower() == "brands")
                    {
                        brands.Add(value.ToUpper());
                        continue;
                    }

                    if (!specsMap.ContainsKey(key))
                    {
                        specsMap[key] = new HashSet<string>();
                    }
                    specsMap[key].Add(value);
                }
            }
        }

        // Convert HashSets to Lists and sort them
        var availableSpecs = specsMap.ToDictionary(
            kvp => kvp.Key,
            kvp => kvp.Value.OrderBy(v => v).ToList()
        );

        return Ok(new
        {
            Brands = brands.OrderBy(b => b).ToList(),
            AvailableSpecs = availableSpecs,
            MinPrice = minPrice,
            MaxPrice = maxPrice
        });
    }

    // GET: api/Products/5
    [HttpGet("{id}")]
    [AllowAnonymous]
    public async Task<ActionResult<ProductDto>> GetProduct(Guid id)
    {
        var product = await _context.Products.Include(p => p.Category).FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted);

        if (product == null)
        {
            return NotFound(new { message = "ไม่พบสินค้าที่คุณค้นหา" });
        }

        var dto = new ProductDto
        {
            Id = product.Id,
            Sku = product.Sku,
            Name = product.Name,
            Brand = product.Brand,
            ModelName = product.ModelName,
            Description = product.Description,
            Price = product.Price,
            Cost = product.Cost,
            OnHandQuantity = product.OnHandQuantity,
            ReservedQuantity = product.ReservedQuantity,
            AvailableQuantity = product.OnHandQuantity - product.ReservedQuantity,
            Tags = product.Tags,
            Status = product.Status,
            IsFeatured = product.IsFeatured,
            SoldCount = product.SoldCount,
            ViewCount = product.ViewCount,
            Specifications = product.Specifications != null ? JsonDocument.Parse(product.Specifications.RootElement.GetRawText()).RootElement : null,
            CategoryId = product.CategoryId,
            CategoryName = product.Category != null ? product.Category.Name : "N/A",
            Image = product.Image != null ? new ProductImageDto { Url = product.Image.Url, PublicId = product.Image.PublicId } : null
        };

        return Ok(dto);
    }

    // POST: api/Products
    [HttpPost]
    [Authorize(Roles = "Admin,Purchasing")] 
    public async Task<ActionResult<ProductDto>> CreateProduct(CreateProductDto dto)
    {
        if (await _context.Products.AnyAsync(p => p.Sku == dto.Sku))
        {
            return BadRequest(new { message = "SKU นี้มีในระบบแล้ว" });
        }

        var product = new Product
        {
            Sku = dto.Sku,
            Name = dto.Name,
            Brand = dto.Brand,
            ModelName = dto.ModelName,
            Description = dto.Description,
            Price = dto.Price,
            Cost = dto.Cost,
            Tags = dto.Tags,
            Status = dto.Status,
            IsFeatured = dto.IsFeatured,
            CategoryId = dto.CategoryId,
            Image = dto.Image != null ? new ProductImage 
            { 
                Url = dto.Image.Url ?? "", 
                PublicId = dto.Image.PublicId ?? "" 
            } : new ProductImage()
        };

        if (dto.Specifications.HasValue)
        {
            product.Specifications = JsonDocument.Parse(dto.Specifications.Value.GetRawText());
        }

        _context.Products.Add(product);
        await _context.SaveChangesAsync();
        await _aiService.TryEmbedProductAsync(_context, product.Id);

        return CreatedAtAction(nameof(GetProduct), new { id = product.Id }, new { message = "สร้างข้อมูลสินค้าสำเร็จ!" });
    }

    // POST: api/Products/upload-temp-image
    [HttpPost("upload-temp-image")]
    [Authorize(Roles = "Admin,Purchasing")]
    public async Task<IActionResult> UploadTempImage(IFormFile file)
    {
        var result = await _photoService.AddPhotoAsync(file);
        if (result.Error != null) return BadRequest(new { message = result.Error.Message });

        return Ok(new { 
            message = "อัปโหลดรูปภาพสำเร็จ",
            imageUrl = result.SecureUrl.AbsoluteUri,
            publicId = result.PublicId
        });
    }

    // PUT: api/Products/5
    [HttpPut("{id}")]
    [Authorize(Roles = "Admin,Purchasing")]
    public async Task<IActionResult> UpdateProduct(Guid id, UpdateProductDto dto)
    {
        var product = await _context.Products.FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted);
        if (product == null)
        {
            return NotFound(new { message = "ไม่พบสินค้าที่คุณค้นหา" });
        }

        if (product.Sku != dto.Sku && await _context.Products.AnyAsync(x => x.Sku == dto.Sku))
        {
            return BadRequest(new { message = "SKU นี้มีในระบบแล้ว" });
        }

        product.Sku = dto.Sku;
        product.Name = dto.Name;
        product.Brand = dto.Brand;
        product.ModelName = dto.ModelName;
        product.Description = dto.Description;
        product.Price = dto.Price;
        product.Cost = dto.Cost;
        product.Tags = dto.Tags;
        product.Status = dto.Status;
        product.IsFeatured = dto.IsFeatured;
        product.CategoryId = dto.CategoryId;

        if (dto.Specifications.HasValue)
        {
            product.Specifications = JsonDocument.Parse(dto.Specifications.Value.GetRawText());
        }
        else
        {
            product.Specifications = null;
        }

        await _context.SaveChangesAsync();
        await _aiService.TryEmbedProductAsync(_context, product.Id);

        return Ok(new { message = "อัปเดตข้อมูลสำเร็จ" });
    }

    // PATCH: api/Products/5/price
    [HttpPatch("{id}/price")]
    [Authorize(Roles = "Admin,Sales")]
    public async Task<IActionResult> PatchPrice(Guid id, PatchProductPriceDto dto)
    {
        var product = await _context.Products.FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted);
        if (product == null) return NotFound(new { message = "ไม่พบสินค้าที่คุณค้นหา" });

        product.Price = dto.Price;
        product.Cost = dto.Cost;

        await _context.SaveChangesAsync();
        await _aiService.TryEmbedProductAsync(_context, product.Id);
        return Ok(new { message = "อัปเดตราคาต้นทุนและราคาขายสำเร็จ" });
    }

    // DELETE: api/Products/5
    [HttpDelete("{id}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteProduct(Guid id)
    {
        var product = await _context.Products.FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted);
        if (product == null)
        {
            return NotFound(new { message = "ไม่พบสินค้าที่คุณค้นหา" });
        }

        // ระบบ Soft Delete (เราแค่เปลี่ยนสถานะ IsDeleted เป็น true)
        product.IsDeleted = true;
        await _context.SaveChangesAsync();

        return Ok(new { message = "ลบสินค้าเรียบร้อยแล้ว (Soft Delete)" });
    }

    // POST: api/Products/5/image
    [HttpPost("{id}/image")]
    [Authorize(Roles = "Admin,Purchasing")]
    public async Task<IActionResult> AddProductImage(Guid id, IFormFile file)
    {
        var product = await _context.Products.FirstOrDefaultAsync(p => p.Id == id && !p.IsDeleted);
        if (product == null) return NotFound(new { message = "ไม่พบสินค้า" });

        var result = await _photoService.AddPhotoAsync(file);

        if (result.Error != null) return BadRequest(new { message = result.Error.Message });

        // Delete old photo if it exists
        if (product.Image != null && !string.IsNullOrEmpty(product.Image.PublicId))
        {
            await _photoService.DeletePhotoAsync(product.Image.PublicId);
        }

        if (product.Image == null) product.Image = new ProductImage();
        product.Image.Url = result.SecureUrl.AbsoluteUri;
        product.Image.PublicId = result.PublicId;

        await _context.SaveChangesAsync();

        return Ok(new { 
            message = "อัปโหลดรูปภาพสำเร็จ",
            imageUrl = product.Image.Url 
        });
    }

    private static List<Product> FilterProductsBySearch(List<Product> products, string search)
    {
        var raw = search.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(raw)) return products;

        var thaiMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["จอคอม"] = "monitor",
            ["หน้าจอ"] = "monitor",
            ["มอนิเตอร์"] = "monitor",
            ["จอ"] = "monitor",
            ["เมาส์"] = "mouse",
            ["เม้าส์"] = "mouse",
            ["การ์ดจอ"] = "graphics card",
            ["โน้ตบุ๊ก"] = "notebook",
            ["โน๊ตบุ๊ค"] = "notebook",
            ["โน้ตบุ๊ค"] = "notebook",
            ["แล็ปท็อป"] = "notebook",
            ["เล่นเกม"] = "gaming",
            ["เกมมิ่ง"] = "gaming"
        };

        var expandedTerms = new List<string>();
        foreach (var part in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var term = part;
            foreach (var kv in thaiMap)
            {
                if (term.Contains(kv.Key))
                {
                    term = kv.Value;
                    break;
                }
            }
            expandedTerms.Add(term);
        }

        return products
            .Select(p =>
            {
                var specsRaw = p.Specifications != null ? p.Specifications.RootElement.GetRawText() : string.Empty;
                var tagsRaw = p.Tags != null && p.Tags.Length > 0 ? string.Join(" ", p.Tags) : string.Empty;
                var haystack = $"{p.Name} {p.Sku} {p.Brand} {p.ModelName} {p.Category?.Name} {tagsRaw} {p.Description} {specsRaw}".ToLowerInvariant();

                // Every term (or its original raw substring) must match somewhere
                var allMatch = expandedTerms.All(t =>
                    haystack.Contains(t) ||
                    (t.EndsWith("s") && t.Length > 3 && haystack.Contains(t[..^1])));

                if (!allMatch && !haystack.Contains(raw))
                    return new { Product = p, Score = 0 };

                int score = 1;
                if ((p.Name ?? string.Empty).ToLowerInvariant().Contains(raw)) score += 10;
                if ((p.Sku ?? string.Empty).ToLowerInvariant().Contains(raw)) score += 8;
                if ((p.Brand ?? string.Empty).ToLowerInvariant().Contains(raw)) score += 5;
                if ((p.Category?.Name ?? string.Empty).ToLowerInvariant().Contains(expandedTerms[0])) score += 4;
                return new { Product = p, Score = score };
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .Select(x => x.Product)
            .ToList();
    }
}
