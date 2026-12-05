// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Backend;

[ApiController]
[Route("api")]
public class ShopController : ControllerBase
{
    private readonly OrderStore _store;
    private readonly ILogger<ShopController> _logger;

    public ShopController(OrderStore store, ILogger<ShopController> logger)
    {
        _store = store;
        _logger = logger;
    }

    [HttpGet("products")]
    public IActionResult Products([FromQuery, StringLength(80)] string? search,
        [FromQuery, Range(typeof(decimal), "0", "100000")] decimal? maxPrice)
    {
        lock (_store.SyncRoot)
        {
            var products = _store.Products.Values.Where(p =>
                (string.IsNullOrEmpty(search) || p.Name.Contains(search, StringComparison.OrdinalIgnoreCase)) &&
                (!maxPrice.HasValue || p.Price <= maxPrice.Value)).OrderBy(p => p.Id).ToArray();
            return Ok(new { items = products, total = products.Length, currency = "USD" });
        }
    }

    [HttpGet("orders")]
    public IActionResult Orders([FromQuery] OrderQuery query)
    {
        if (query.Status is not null && query.Status != "pending" && query.Status != "cancelled")
        {
            ModelState.AddModelError("status", "Use pending or cancelled.");
            return ValidationProblem(ModelState);
        }

        lock (_store.SyncRoot)
        {
            var orders = _store.Orders.Values.Where(o =>
                (query.Status is null || o.Status == query.Status) &&
                (query.CustomerId is null || o.CustomerId == query.CustomerId)).OrderByDescending(o => o.Id).ToArray();
            return Ok(new
            {
                items = orders.Skip((query.Page - 1) * query.PageSize).Take(query.PageSize).ToArray(),
                total = orders.Length,
                query.Page,
                query.PageSize,
            });
        }
    }

    [HttpGet("orders/{id:int}")]
    public IActionResult Order(int id)
    {
        lock (_store.SyncRoot)
        {
            return _store.Orders.TryGetValue(id, out var order)
                ? Ok(order)
                : Problem(statusCode: 404, title: "Order not found", detail: $"Order {id} does not exist.");
        }
    }

    [HttpPost("orders")]
    public IActionResult Create([FromBody] CreateOrder request)
    {
        // ApiController handles missing/malformed JSON and property validation first.
        // Validate duplicate and null lines before reading or changing inventory.
        var items = request.Items!;
        if (items.Any(line => line is null) ||
            items.Select(line => line!.ProductId).Distinct().Count() != items.Count)
        {
            ModelState.AddModelError("items", "Each product must appear once and order lines cannot be null.");
            return ValidationProblem(ModelState);
        }

        lock (_store.SyncRoot)
        {
            var lines = new List<OrderLine>();
            foreach (var line in items)
            {
                if (!_store.Products.TryGetValue(line!.ProductId, out var product))
                {
                    return Problem(statusCode: 404, title: "Product not found", detail: $"Product {line.ProductId} does not exist.");
                }
                if (product.Stock < line.Quantity)
                {
                    _logger.LogWarning("Insufficient stock for {ProductId}; requested {Quantity}, available {Stock}",
                        product.Id, line.Quantity, product.Stock);
                    return Problem(statusCode: 409, title: "Insufficient stock",
                        detail: $"Product {product.Id} has {product.Stock} units available; requested {line.Quantity}.");
                }
                lines.Add(new OrderLine(product.Id, product.Name, line.Quantity, product.Price));
            }

            if (request.PaymentMethod == "declined")
            {
                _logger.LogWarning("Simulated payment decline for an order with {LineCount} lines", lines.Count);
                return Problem(statusCode: 422, title: "Payment declined",
                    detail: "The simulated payment was declined. Use paymentMethod 'card' to succeed.");
            }

            foreach (var line in lines)
            {
                var product = _store.Products[line.ProductId];
                _store.Products[line.ProductId] = product with { Stock = product.Stock - line.Quantity };
            }
            var order = new ShopOrder(++_store.LastOrderId, request.CustomerId!, "pending",
                lines.ToArray(), lines.Sum(line => line.UnitPrice * line.Quantity), "USD", DateTimeOffset.UtcNow);
            _store.Orders.Add(order.Id, order);
            _logger.LogInformation("Created order {OrderId} with {LineCount} lines, total {Total} {Currency}",
                order.Id, order.Items.Length, order.Total, order.Currency);
            // Relative Location keeps the resource reachable through the frontend proxy.
            return Created($"/api/orders/{order.Id}", order);
        }
    }

    [HttpPost("orders/{id:int}/cancel")]
    public IActionResult Cancel(int id)
    {
        lock (_store.SyncRoot)
        {
            if (!_store.Orders.TryGetValue(id, out var order))
            {
                return Problem(statusCode: 404, title: "Order not found", detail: $"Order {id} does not exist.");
            }
            if (order.Status == "cancelled")
            {
                return Problem(statusCode: 409, title: "Order already cancelled", detail: $"Order {id} cannot be cancelled twice.");
            }

            foreach (var line in order.Items)
            {
                var product = _store.Products[line.ProductId];
                _store.Products[line.ProductId] = product with { Stock = product.Stock + line.Quantity };
            }
            order = order with { Status = "cancelled" };
            _store.Orders[id] = order;
            _logger.LogInformation("Cancelled order {OrderId}; inventory restored", id);
            return Ok(order);
        }
    }
}

public sealed class CreateOrder
{
    [Required, StringLength(40, MinimumLength = 1)]
    public string? CustomerId { get; set; }

    [Required, MinLength(1), MaxLength(20)]
    public List<CreateOrderLine?>? Items { get; set; }

    [Required, RegularExpression("^(card|declined)$")]
    public string PaymentMethod { get; set; } = "card";
}

public sealed class CreateOrderLine
{
    [Range(1, int.MaxValue)]
    public int ProductId { get; set; }

    [Range(1, 100)]
    public int Quantity { get; set; }
}

public sealed class OrderQuery
{
    [StringLength(40)]
    public string? CustomerId { get; set; }
    public string? Status { get; set; }
    [Range(1, 1000000)]
    public int Page { get; set; } = 1;
    [Range(1, 50)]
    public int PageSize { get; set; } = 10;
}

public sealed record Product(int Id, string Name, decimal Price, int Stock);
public sealed record OrderLine(int ProductId, string Name, int Quantity, decimal UnitPrice);
public sealed record ShopOrder(int Id, string CustomerId, string Status, OrderLine[] Items,
    decimal Total, string Currency, DateTimeOffset CreatedAt);

// One store per backend process. Immutable records and the shared lock keep inventory
// and orders consistent while parallel requests are being tested.
public sealed class OrderStore
{
    internal object SyncRoot { get; } = new();
    internal Dictionary<int, Product> Products { get; } = new()
    {
        [1] = new(1, "Coffee mug", 25m, 9),
        [2] = new(2, "Notebook", 8m, 20),
        [3] = new(3, "Headphones", 120m, 0),
    };
    internal Dictionary<int, ShopOrder> Orders { get; } = new()
    {
        [1000] = new(1000, "alice", "pending", new[] { new OrderLine(1, "Coffee mug", 1, 25m) }, 25m, "USD", DateTimeOffset.UtcNow),
    };
    internal int LastOrderId { get; set; } = 1000;
}
