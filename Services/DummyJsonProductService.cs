
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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

    private const string KitchenProductsEndpoint =
        "products/category/kitchen-accessories?limit=0";

    private const string Appliances = "Kitchen Appliances";
    private const string Cookware = "Cookware";
    private const string Storage = "Food Storage and Organization";
    private const string Utensils = "Utensils and Accessories";

    // Prevent simultaneous imports within the same application instance.
    private static readonly SemaphoreSlim SyncLock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] RequiredCategories =
    [
        Appliances,
        Cookware,
        Storage,
        Utensils
    ];

    // Explicit category assignments for the current DummyJSON catalog.
    private static readonly Dictionary<int, string> KnownProductCategories = new()
    {
        // Kitchen Appliances
        [51] = Appliances, // Boxed Blender
        [56] = Appliances, // Electric Stove
        [61] = Appliances, // Hand Blender
        [66] = Appliances, // Microwave Oven

        // Cookware
        [52] = Cookware, // Carbon Steel Wok
        [68] = Cookware, // Pan
        [71] = Cookware, // Silver Pot With Glass Cap

        // Food Storage and Organization
        [62] = Storage, // Ice Cube Tray
        [65] = Storage, // Lunch Box
        [67] = Storage, // Mug Tree Stand
        [73] = Storage, // Spice Rack

        // Utensils and Accessories
        [48] = Utensils, // Bamboo Spatula
        [49] = Utensils, // Black Aluminium Cup
        [50] = Utensils, // Black Whisk
        [53] = Utensils, // Chopping Board
        [54] = Utensils, // Citrus Squeezer Yellow
        [55] = Utensils, // Egg Slicer
        [57] = Utensils, // Fine Mesh Strainer
        [58] = Utensils, // Fork
        [59] = Utensils, // Glass
        [60] = Utensils, // Grater Black
        [63] = Utensils, // Kitchen Sieve
        [64] = Utensils, // Knife
        [69] = Utensils, // Plate
        [70] = Utensils, // Red Tongs
        [72] = Utensils, // Slotted Turner
        [74] = Utensils, // Spoon
        [75] = Utensils, // Tray
        [76] = Utensils, // Wooden Rolling Pin
        [77] = Utensils  // Yellow Peeler
    };

    // Fallback classification for future API products.
    private static readonly string[] UtensilKeywords =
    [
        "spatula", "whisk", "turner", "tongs", "peeler",
        "masher", "oven mitt", "oven gloves", "rolling pin",
        "knife", "fork", "spoon", "strainer", "sieve",
        "grater", "slicer", "chopping board", "cutting board",
        "squeezer", "pot holder", "pan scraper"
    ];

    private static readonly string[] ApplianceKeywords =
    [
        "blender", "microwave", "stove", "oven", "mixer",
        "kettle", "toaster", "cooker", "coffee maker",
        "espresso machine", "air fryer", "food processor"
    ];

    private static readonly string[] CookwareKeywords =
    [
        "pan", "pot", "wok", "skillet", "dutch oven",
        "casserole", "saucepan", "roaster", "baking dish",
        "baking sheet", "frying pan", "stockpot"
    ];

    private static readonly string[] StorageKeywords =
    [
        "storage", "container", "jar", "lunch box",
        "spice rack", "rack", "holder", "mug tree",
        "ice cube tray", "organizer", "canister"
    ];

    /// <summary>
    /// Imports new kitchen products from DummyJSON.
    /// Existing products are never overwritten, preserving
    /// inventory quantities, prices, categories, images,
    /// reorder levels, and historical sales.
    /// </summary>
    public async Task<DummyJsonSyncResult> SyncKitchenProductsAsync(
        CancellationToken cancellationToken = default)
    {
        if (!auth.IsAuthenticated)
        {
            throw new InvalidOperationException(
                "You must be signed in to sync products from DummyJSON.");
        }

        // Avoid overlapping synchronization requests.
        if (!await SyncLock.WaitAsync(0, cancellationToken))
        {
            throw new InvalidOperationException(
                "A product import is already in progress. Please try again shortly.");
        }

        try
        {
            var remoteProducts =
                await FetchKitchenProductsAsync(cancellationToken);

            if (remoteProducts.Count == 0)
            {
                throw new InvalidOperationException(
                    "DummyJSON returned no kitchen products. No inventory changes were made.");
            }

            if (!auth.IsAuthenticated)
            {
                throw new InvalidOperationException(
                    "Your session has ended. Please sign in again.");
            }

            await using var db =
                await factory.CreateDbContextAsync(cancellationToken);

            var categories = await db.Categories
                .AsNoTracking()
                .ToListAsync(cancellationToken);

            // Validate the four required categories before importing.
            // Do not create, rename, or delete categories automatically.
            var categoryIds = new Dictionary<string, int>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var categoryName in RequiredCategories)
            {
                var matches = categories
                    .Where(c => string.Equals(
                        c.Name,
                        categoryName,
                        StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (matches.Count != 1)
                {
                    throw new InvalidOperationException(
                        $"The required category '{categoryName}' is missing or duplicated. " +
                        "Please correct the categories before importing products.");
                }

                categoryIds[categoryName] = matches[0].Id;
            }

            // Read only existing SKUs. Existing products are not tracked
            // or modified by the import process.
            var existingSkus = await db.Products
                .AsNoTracking()
                .Select(p => p.Sku)
                .ToListAsync(cancellationToken);

            var knownSkus = new HashSet<string>(
                existingSkus.Select(sku => sku.Trim()),
                StringComparer.OrdinalIgnoreCase);

            var addedCount = 0;
            var skippedCount = 0;

            foreach (var remote in remoteProducts)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var name = Truncate(
                    remote.Title?.Trim() ?? "", 100);

                if (string.IsNullOrWhiteSpace(name) ||
                    remote.Id <= 0)
                {
                    skippedCount++;
                    continue;
                }

                var sku = string.IsNullOrWhiteSpace(remote.Sku)
                    ? $"DJ-{remote.Id:D3}"
                    : remote.Sku.Trim().ToUpperInvariant();

                // Reject invalid SKUs rather than truncating them
                // and potentially creating an unintended collision.
                if (sku.Length > 30)
                {
                    skippedCount++;
                    continue;
                }

                // Never overwrite an existing product.
                if (knownSkus.Contains(sku))
                {
                    skippedCount++;
                    continue;
                }

                // Respect the validation limits in Product.cs.
                if (remote.Price < 0.01m ||
                    remote.Price > 1000000m ||
                    remote.Stock < 0 ||
                    remote.Stock > 1000000)
                {
                    skippedCount++;
                    continue;
                }

                var categoryName = ResolveCategoryName(
                    remote.Id,
                    name,
                    remote.Tags);

                var product = new Product
                {
                    Name = name,
                    Sku = sku,
                    CategoryId = categoryIds[categoryName],
                    Price = Math.Round(remote.Price, 2),
                    Quantity = remote.Stock,
                    ReorderLevel = 5,
                    ImageUrl = ValidateImageUrl(remote.Thumbnail)
                };

                db.Products.Add(product);

                // Prevent duplicates within the same API response.
                knownSkus.Add(sku);

                addedCount++;
            }

            if (addedCount > 0)
            {
                if (!auth.IsAuthenticated)
                {
                    throw new InvalidOperationException(
                        "Your session has ended. Please sign in again.");
                }

                // Save all new products together.
                await db.SaveChangesAsync(cancellationToken);
            }

            return new DummyJsonSyncResult(
                AddedCount: addedCount,
                UpdatedCount: 0,
                SkippedCount: skippedCount,
                TotalFetched: remoteProducts.Count);
        }
        catch (DbUpdateException ex)
        {
            throw new InvalidOperationException(
                "The product import could not be saved. " +
                "A duplicate SKU or another database conflict may have occurred. " +
                "Please refresh your inventory and try again.",
                ex);
        }
        catch (System.Data.Common.DbException ex)
        {
            throw new InvalidOperationException(
                "The inventory database is temporarily unavailable. " +
                "Please try again shortly.",
                ex);
        }
        finally
        {
            SyncLock.Release();
        }
    }

    private async Task<List<DummyJsonProductDto>>
        FetchKitchenProductsAsync(CancellationToken cancellationToken)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);

        try
        {
            var response =
                await client.GetFromJsonAsync<DummyJsonCategoryResponse>(
                    KitchenProductsEndpoint,
                    JsonOptions,
                    cancellationToken);

            return response?.Products ?? [];
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                "Unable to reach DummyJSON. " +
                "Please check your internet connection and try again.",
                ex);
        }
        catch (OperationCanceledException ex)
            when (!cancellationToken.IsCancellationRequested)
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

    private static string ResolveCategoryName(
        int productId,
        string productName,
        List<string>? tags)
    {
        // Prefer verified mappings for the current catalog.
        if (KnownProductCategories.TryGetValue(
            productId, out var knownCategory))
        {
            return knownCategory;
        }

        var searchableText = tags is { Count: > 0 }
            ? $"{productName} {string.Join(' ', tags)}"
            : productName;

        // Identify accessories before appliances or cookware.
        if (ContainsAnyKeyword(searchableText, UtensilKeywords))
            return Utensils;

        if (ContainsAnyKeyword(searchableText, StorageKeywords))
            return Storage;

        if (ContainsAnyKeyword(searchableText, CookwareKeywords))
            return Cookware;

        if (ContainsAnyKeyword(searchableText, ApplianceKeywords))
            return Appliances;

        return Utensils;
    }

    private static bool ContainsAnyKeyword(
        string text,
        string[] keywords)
    {
        // Match complete words or phrases instead of substrings.
        // For example, "pot" must not match "potato".
        return keywords.Any(keyword =>
            Regex.IsMatch(
                text,
                $@"\b{Regex.Escape(keyword)}\b",
                RegexOptions.IgnoreCase |
                RegexOptions.CultureInvariant));
    }

    private static string ValidateImageUrl(string? value)
    {
        var imageUrl = value?.Trim() ?? "";

        if (imageUrl.Length > 250 ||
            !Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            return "";
        }

        return imageUrl;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength
            ? value
            : value[..maxLength];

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
