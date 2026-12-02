using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using SmartStock.Data;
using SmartStock.Models;

namespace SmartStock.Services;

public record DummyJsonSyncResult(
    int AddedCount,
    int UpdatedCount,
    int SkippedCount,
    int TotalFetched);

public class DummyJsonProductService(
    IHttpClientFactory httpClientFactory,
    IDbContextFactory<SmartStockDbContext> factory,
    AuthService auth)
{
    public const string HttpClientName = "DummyJson";
    public const string KitchenCategorySlug = "kitchen-accessories";
    private const string KitchenProductsEndpoint = "products/category/kitchen-accessories?limit=0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] ApplianceKeywords =
    [
        "blender", "microwave", "stove", "oven", "mixer", "kettle",
        "toaster", "cooker", "coffee maker", "espresso", "air fryer", "electric"
    ];

    private static readonly string[] CookwareKeywords =
    [
        "pan", "pot", "wok", "skillet", "dutch oven", "casserole",
        "saucepan", "roaster", "baking"
    ];

    private static readonly string[] StorageKeywords =
    [
        "storage", "container", "jar", "lunch box", "spice rack",
        "rack", "holder", "mug tree", "ice cube tray", "organizer", "canister"
    ];

    /// <summary>
    /// Fetches kitchen products from DummyJSON's kitchen-accessories category
    /// and adds new products or updates existing matching SKUs in SmartStock.
    /// </summary>
    public async Task<DummyJsonSyncResult> SyncKitchenProductsAsync(CancellationToken cancellationToken = default)
    {
        if (!auth.IsAuthenticated)
            throw new InvalidOperationException("You must be signed in to sync products from DummyJSON.");

        var remoteProducts = await FetchKitchenProductsAsync(cancellationToken);
        if (remoteProducts.Count == 0)
            return new DummyJsonSyncResult(0, 0, 0, 0);

        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var categories = await db.Categories.ToListAsync(cancellationToken);
        if (categories.Count == 0)
        {
            var fallbackCategory = new Category { Name = "Utensils and Accessories" };
            db.Categories.Add(fallbackCategory);
            await db.SaveChangesAsync(cancellationToken);
            categories.Add(fallbackCategory);
        }

        var existingBySku = (await db.Products.ToListAsync(cancellationToken))
            .ToDictionary(p => p.Sku, StringComparer.OrdinalIgnoreCase);

        var addedCount = 0;
        var updatedCount = 0;
        var skippedCount = 0;

        foreach (var remote in remoteProducts)
        {
            var name = Truncate(remote.Title?.Trim() ?? "", 100);
            if (string.IsNullOrWhiteSpace(name))
            {
                skippedCount++;
                continue;
            }

            var rawSku = string.IsNullOrWhiteSpace(remote.Sku)
                ? $"DJ-{remote.Id:D3}"
                : remote.Sku.Trim().ToUpperInvariant();
            var sku = Truncate(rawSku, 30);

            var price = Math.Round(Math.Max(remote.Price, 0.01m), 2);
            var quantity = Math.Max(remote.Stock, 0);
            var imageUrl = remote.Thumbnail?.Trim() ?? "";
            if (imageUrl.Length > 250)
                imageUrl = "";

            var categoryId = ResolveCategoryId(name, remote.Tags, categories);

            if (existingBySku.TryGetValue(sku, out var existing))
            {
                var hasChanges =
                    !string.Equals(existing.Name, name, StringComparison.Ordinal) ||
                    existing.CategoryId != categoryId ||
                    existing.Price != price ||
                    existing.Quantity != quantity ||
                    !string.Equals(existing.ImageUrl, imageUrl, StringComparison.Ordinal);

                if (hasChanges)
                {
                    existing.Name = name;
                    existing.CategoryId = categoryId;
                    existing.Price = price;
                    existing.Quantity = quantity;
                    existing.ImageUrl = imageUrl;
                    updatedCount++;
                }
                else
                {
                    skippedCount++;
                }
            }
            else
            {
                var product = new Product
                {
                    Name = name,
                    Sku = sku,
                    CategoryId = categoryId,
                    Price = price,
                    Quantity = quantity,
                    ReorderLevel = 5,
                    ImageUrl = imageUrl
                };

                db.Products.Add(product);
                existingBySku[sku] = product;
                addedCount++;
            }
        }

        if (addedCount > 0 || updatedCount > 0)
            await db.SaveChangesAsync(cancellationToken);

        return new DummyJsonSyncResult(
            AddedCount: addedCount,
            UpdatedCount: updatedCount,
            SkippedCount: skippedCount,
            TotalFetched: remoteProducts.Count);
    }

    private async Task<List<DummyJsonProductDto>> FetchKitchenProductsAsync(CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);

        try
        {
            var response = await client.GetFromJsonAsync<DummyJsonCategoryResponse>(
                KitchenProductsEndpoint,
                JsonOptions,
                cancellationToken);

            return response?.Products ?? [];
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"Unable to reach DummyJSON ({ex.Message}). Please check your internet connection and try again.",
                ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "The request to DummyJSON timed out. Please try again.",
                ex);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                "DummyJSON returned an unexpected response format.",
                ex);
        }
    }

    private static int ResolveCategoryId(
        string productName,
        List<string>? tags,
        List<Category> categories)
    {
        var searchableText = tags is { Count: > 0 }
            ? $"{productName} {string.Join(' ', tags)}"
            : productName;

        string targetCategoryName;
        if (ContainsAnyKeyword(searchableText, ApplianceKeywords))
            targetCategoryName = "Kitchen Appliances";
        else if (ContainsAnyKeyword(searchableText, CookwareKeywords))
            targetCategoryName = "Cookware";
        else if (ContainsAnyKeyword(searchableText, StorageKeywords))
            targetCategoryName = "Food Storage and Organization";
        else
            targetCategoryName = "Utensils and Accessories";

        var match = categories.FirstOrDefault(
            c => c.Name.Equals(targetCategoryName, StringComparison.OrdinalIgnoreCase));

        return match?.Id
            ?? categories.FirstOrDefault(
                c => c.Name.Equals("Utensils and Accessories", StringComparison.OrdinalIgnoreCase))?.Id
            ?? categories[0].Id;
    }

    private static bool ContainsAnyKeyword(string text, string[] keywords) =>
        keywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase));

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private sealed class DummyJsonCategoryResponse
    {
        [JsonPropertyName("products")]
        public List<DummyJsonProductDto> Products { get; set; } = [];
    }

    private sealed class DummyJsonProductDto
    {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("sku")]
        public string? Sku { get; set; }

        [JsonPropertyName("price")]
        public decimal Price { get; set; }

        [JsonPropertyName("stock")]
        public int Stock { get; set; }

        [JsonPropertyName("thumbnail")]
        public string? Thumbnail { get; set; }

        [JsonPropertyName("tags")]
        public List<string>? Tags { get; set; }
    }
}
