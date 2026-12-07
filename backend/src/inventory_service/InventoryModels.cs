using System.Collections.Concurrent;
using BuildingBlocks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InventoryService;

public sealed class InventoryOptions
{
    public const string SectionName = "Inventory";

    public int DefaultInitialQuantity { get; set; } = 100;
    public Dictionary<string, int> InitialQuantities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class DonutStockItem
{
    public required Guid DonutId { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string Picture { get; init; }
    public required decimal Price { get; init; }
    public decimal Discount { get; init; }
    public bool IsFilled { get; init; }
    public bool IsGlazed { get; init; }
    public DonutMacros Macros { get; init; } = new(null, null, null, null);
    public int InitialQuantity { get; set; }
    public int AvailableQuantity { get; set; }
    public int ReservedQuantity { get; set; }
    public bool SimulateTransientFailure { get; set; }
    public bool SimulatePermanentFailure { get; set; }
}

public sealed record DonutMacros(int? Calories, int? Protein, int? Fat, int? Carbs);

public sealed record StockMutationResult(
    bool Accepted,
    string Status,
    string? Reason = null,
    ErrorKind? ErrorKind = null);

public sealed record StockFaultSimulationRequest(
    Guid DonutId,
    bool SimulateTransientFailure = false,
    bool SimulatePermanentFailure = false,
    int? SetAvailableQuantity = null);

public sealed class InventoryStore
{
    private readonly IDbContextFactory<InventoryDbContext> _dbContextFactory;
    private readonly InventoryOptions _options;

    public ConcurrentDictionary<Guid, DonutStockItem> Items { get; } = new();
    public List<DonutStockItem> Catalog { get; } = [];
    public ConcurrentDictionary<string, StockMutationResult> ProcessedCommands { get; } = new();

    public InventoryStore(
        IDbContextFactory<InventoryDbContext> dbContextFactory,
        IOptions<InventoryOptions> options)
    {
        _dbContextFactory = dbContextFactory;
        _options = options.Value;
        if (_options.DefaultInitialQuantity < 0)
            throw new InvalidOperationException("Inventory:DefaultInitialQuantity cannot be negative.");

        using var database = _dbContextFactory.CreateDbContext();
        var storedItems = database.StockItems.AsNoTracking().ToList();
        var defaultDonuts = CreateDefaultDonuts();
        if (storedItems.Count == 0)
        {
            SeedDefaultDonuts(defaultDonuts);
            ValidateConfiguredItems(Catalog.Select(item => item.Name));
            PersistState();
        }
        else
        {
            ValidateConfiguredItems(storedItems.Select(item => item.Name));
            var macrosByName = defaultDonuts.ToDictionary(
                item => item.Name,
                item => item.Macros,
                StringComparer.OrdinalIgnoreCase);
            var stockChanged = false;
            foreach (var storedItem in storedItems)
            {
                if (storedItem.Name == "Gingerbread Spice" && storedItem.Picture == "cinnamon_roll_twist.png")
                {
                    storedItem.Picture = "gingerbread_spice.png";
                    stockChanged = true;
                }

                var targetInitialQuantity = GetInitialQuantity(storedItem.Name);
                var quantityDelta = targetInitialQuantity - storedItem.InitialQuantity;
                var updatedAvailableQuantity = checked(storedItem.AvailableQuantity + quantityDelta);
                if (targetInitialQuantity < storedItem.ReservedQuantity || updatedAvailableQuantity < 0)
                {
                    throw new InvalidOperationException(
                        $"Initial stock for '{storedItem.Name}' cannot be reduced below its reserved/sold quantity.");
                }

                if (quantityDelta != 0)
                {
                    storedItem.InitialQuantity = targetInitialQuantity;
                    storedItem.AvailableQuantity = updatedAvailableQuantity;
                    stockChanged = true;
                }

                var hasDefaultMacros = macrosByName.TryGetValue(
                    storedItem.Name,
                    out var defaultMacros);
                var storedMacros = new DonutMacros(
                    storedItem.Calories,
                    storedItem.Protein,
                    storedItem.Fat,
                    storedItem.Carbs);
                var item = FromEntity(
                    storedItem,
                    hasDefaultMacros ? defaultMacros : null);
                if (hasDefaultMacros && storedMacros != defaultMacros)
                    stockChanged = true;

                Items[item.DonutId] = item;
                Catalog.Add(item);
            }

            if (stockChanged)
                PersistState();
        }

        foreach (var command in database.ProcessedCommands.AsNoTracking())
        {
            ProcessedCommands[command.IdempotencyKey] = new StockMutationResult(
                command.Accepted,
                command.Status,
                command.Reason,
                command.ErrorKind);
        }
    }

    public void PersistState(
        string? routingKey = null,
        object? eventPayload = null,
        DateTimeOffset? nextAttemptAt = null,
        OutboxMessageEntity? additionalMessage = null)
    {
        using var database = _dbContextFactory.CreateDbContext();
        using var transaction = database.Database.BeginTransaction();

        var storedItems = database.StockItems.ToDictionary(item => item.DonutId);
        foreach (var item in Items.Values)
        {
            if (!storedItems.TryGetValue(item.DonutId, out var entity))
            {
                entity = new InventoryStockEntity { DonutId = item.DonutId };
                database.StockItems.Add(entity);
            }

            CopyToEntity(item, entity);
        }

        var storedCommands = database.ProcessedCommands
            .ToDictionary(command => command.IdempotencyKey);
        foreach (var (key, result) in ProcessedCommands)
        {
            if (!storedCommands.TryGetValue(key, out var entity))
            {
                entity = new ProcessedInventoryCommandEntity { IdempotencyKey = key };
                database.ProcessedCommands.Add(entity);
            }

            entity.Accepted = result.Accepted;
            entity.Status = result.Status;
            entity.Reason = result.Reason;
            entity.ErrorKind = result.ErrorKind;
        }

        if (routingKey is not null && eventPayload is not null)
        {
            database.Set<OutboxMessageEntity>().Add(
                OutboxMessage.Create(routingKey, eventPayload, DateTimeOffset.UtcNow, nextAttemptAt));
        }
        if (additionalMessage is not null)
            database.Set<OutboxMessageEntity>().Add(additionalMessage);

        database.SaveChanges();
        transaction.Commit();
    }

    private void SeedDefaultDonuts(IEnumerable<DonutStockItem> defaults)
    {
        foreach (var item in defaults)
        {
            item.InitialQuantity = GetInitialQuantity(item.Name);
            item.AvailableQuantity = item.InitialQuantity;
            Items[item.DonutId] = item;
            Catalog.Add(item);
        }
    }

    private static DonutStockItem[] CreateDefaultDonuts() =>
    [
        CreateDonut(21, "Strawberry Velvet Kiss", "strawberry_velvet_kiss.png", 5.99m,
            "Pure romance in every bite! This artisanal donut is generously filled with a velvety strawberry mascarpone cream, coated in a luscious strawberry glaze, and decorated with dollops of whipped cream crowned with fresh, juicy strawberry halves.",
            new DonutMacros(410, 24, 189, 192), discount: 0.40m),
        CreateDonut(16, "Peanut Butter Pop", "peanut_butter_pop.png", 6.99m,
            "A peanut butter lover's dream come true! This donut is filled with a rich and creamy peanut butter cream, coated in a smooth peanut butter glaze, and topped with crunchy chopped peanuts and miniature peanut butter cups.",
            new DonutMacros(340, 36, 225, 176)),
        CreateDonut(14, "Matcha Zen Garden", "matcha_zen_garden.png", 5.55m,
            "Find your inner peace with every bite! This artisanal donut is filled with a smooth, sweet matcha cream, coated in an authentic green tea matcha glaze, elegantly drizzled with white chocolate lines like a Zen garden, and finished with toasted sesame seeds.",
            new DonutMacros(370, 20, 144, 200)),
        CreateDonut(22, "Triple Choco Overload", "triple_choco_overload.png", 5.99m,
            "Prepare for the ultimate cocoa awakening! Crafted with a rich chocolate dough, this decadent creation hides a velvety dark truffle filling inside. Drenched in a glossy fudge glaze and crowned with fudgy brownie cubes and a double-chocolate chip medley, it's a chocoholic's wildest dream come true.",
            new DonutMacros(450, 24, 207, 212)),
        CreateDonut(18, "Simple Sugar Dust", "simple_sugar_dust.png", 3.99m,
            "Pure, nostalgic simplicity in every bite! This artisanal donut features a golden, fluffy dough dusted with a light layer of powdered sugar for a classic melt-in-your-mouth delight.",
            new DonutMacros(240, 15, 80, 140), isFilled: false, isGlazed: false),
        CreateDonut(17, "Pistachio Paradise", "pistachio_paradise.png", 6.99m,
            "A luxurious treat for true nut lovers! This artisanal donut features a rich pistachio cream filling, dipped in a silky pistachio glaze, and topped with crunchy chopped pistachios and a hint of fresh mint.",
            new DonutMacros(440, 28, 225, 188)),
        CreateDonut(2, "Blueberry Cloud", "bluberry_cloud.png", 4.55m,
            "A light and whimsical treat as soft as a cloud! This artisanal donut features a golden, fluffy base dipped in a sweet blueberry glaze and topped with fluffy mini marshmallows.",
            new DonutMacros(295, 12, 108, 176), isFilled: false),
        CreateDonut(13, "Maple Bacon Crunch", "maple_bacon_crunch.png", 5.99m,
            "The ultimate sweet and savory masterpiece! This artisanal donut is filled with a rich maple brown sugar cream, coated in a glossy maple glaze, and generously topped with crispy, savory bacon bits for an incredible crunch.",
            new DonutMacros(420, 28, 207, 180)),
        CreateDonut(7, "Cookies & Cream", "cookies_and_cream.png", 5.35m,
            "A decadent treat for cookie enthusiasts! This artisanal donut features a fluffy cookies-and-cream filling, dipped in a velvety white chocolate glaze, and generously topped with crunchy Oreo cookie chunks and dark cocoa crumbles.",
            new DonutMacros(405, 22, 180, 202)),
        CreateDonut(1, "Blood Orange Blaze", "blood_orange_blaze.png", 5.99m,
            "A wickedly delicious Halloween creation! This artisanal donut is filled with a tangy blood orange curd, dipped in a glossy crimson blood orange glaze, and topped with crunchy dark cocoa cookie crumbles for a spooky, fiery finish.",
            new DonutMacros(375, 16, 144, 216)),
        CreateDonut(12, "Lemon Mallow Dream", "lemon_mallow_dream.png", 5.55m,
            "A refreshing harmony of zesty citrus and fluffy sweetness! This artisanal donut features a tangy lemon curd filling, dipped in a zesty lemon white chocolate glaze, and decorated with candied lemon zest, fresh lemon slices, and soft mini marshmallows.",
            new DonutMacros(380, 15, 153, 212)),
        CreateDonut(19, "Starlight", "starlight.png", 4.55m,
            "A magical, star-studded treat for sweet dreamers! This artisanal donut features a golden, airy base dipped in a vibrant blue glaze and sprinkled with colorful star-shaped candies.",
            new DonutMacros(285, 12, 90, 180), isFilled: false),
        CreateDonut(6, "Classic Caramel Glaze", "classic_caramel_glaze.png", 4.55m,
            "Pure, comforting sweetness in every bite! This artisanal donut features a golden, airy base dipped in a smooth, glossy caramel glaze for a timeless melt-in-your-mouth experience.",
            new DonutMacros(280, 16, 99, 164), isFilled: false),
        CreateDonut(9, "Espresso Macchiato Delight", "espresso_macchiato_delight.png", 5.55m,
            "A dream come true for coffee lovers! This artisanal donut is generously filled with a smooth, light coffee cream, coated in a glossy coffee-caramel glaze, elegantly drizzled with rich caramel, and finished with roasted chocolate-covered coffee beans.",
            new DonutMacros(390, 20, 161, 209)),
        CreateDonut(23, "Tropical Adventure", "tropical adventure.png", 5.55m,
            "An exotic getaway in every bite! This artisanal donut features a creamy coconut and tropical fruit filling, topped with a tangy citrus glaze and fine toasted coconut flakes.",
            new DonutMacros(385, 20, 171, 196), discount: 0.56m),
        CreateDonut(5, "Cinnamon Roll Twist", "cinnamon_roll_twist.png", 3.99m,
            "A comforting classic with a twist! This unfilled artisanal donut features a uniquely twisted dough texture, generously coated in aromatic cinnamon sugar, and delicately drizzled with a sweet vanilla glaze for that irresistible bakery-fresh taste.",
            new DonutMacros(340, 16, 126, 196), isFilled: false, isGlazed: false),
        CreateDonut(4, "Choco Hazelnut Luxe", "choco_hazelnut_luxe.png", 6.99m,
            "A perfect balance of rich chocolate and nutty notes! This artisanal donut features a silky chocolate cream filling, topped with a velvety dark chocolate glaze, roasted hazelnuts, and dark chocolate chunks for the perfect crisp finish.",
            new DonutMacros(435, 24, 207, 204), discount: 1.00m),
        CreateDonut(24, "Velvet Raspberry Swirl", "velvet_raspberry_swirl.png", 6.99m,
            "An irresistible blend of creamy and tart flavors! This artisanal donut features a light raspberry mousse filling, dipped in a smooth white chocolate glaze, and topped with freeze-dried raspberries and white chocolate crumbles.",
            new DonutMacros(367, 20, 171, 176), discount: 1.00m),
        CreateDonut(11, "Lavender Rhapsody", "lavender_rasp_rhapsody.png", 6.99m,
            "A delicate balance of floral and fruity notes! This artisanal donut features a rich lavender-raspberry jam filling, topped with a velvety lavender glaze, edible lavender flowers, and freeze-dried raspberry crumbles for the perfect crisp finish.",
            new DonutMacros(396, 20, 170, 205)),
        CreateDonut(3, "Cherry Blossom Breeze", "cherry_blossom_breeze.png", 3.99m,
            "A delicate and graceful treat inspired by springtime blossoms! This unfilled artisanal donut features a soft, golden base coated in a smooth white glaze and sprinkled with colorful, crispy floral and fruit flakes for a light, refreshing crunch.",
            new DonutMacros(295, 12, 99, 184), isFilled: false),
        CreateDonut(10, "Ghostly Green", "ghostly_green.png", 5.99m,
            "A spooktacular surprise that pops in every bite! This Halloween special donut features a smooth vanilla cream filling laced with popping candy, topped with a neon green glaze, dark green slime droplets, and chewy sour apple jelly cubes.",
            new DonutMacros(390, 20, 162, 208)),
        CreateDonut(26, "Gingerbread Spice", "gingerbread_spice.png", 5.99m,
            "Bring the warmth and magic of the holidays straight to your heart! This artisanal donut is filled with a rich, spiced gingerbread cream, coated in a glossy spiced caramel glaze, and decorated with crunchy cookie crumbles and adorable miniature gingerbread figures.",
            new DonutMacros(430, 24, 26, 200)),
        CreateDonut(20, "Strawberry Dream", "strawberry_dream.png", 5.55m,
            "A refreshing splash of berry goodness! This artisanal donut features a creamy strawberry-yogurt filling, coated in a glossy strawberry glaze, and sprinkled with crunchy freeze-dried strawberry crumbles.",
            new DonutMacros(380, 20, 145, 199)),
        CreateDonut(25, "Witches Brew", "witches_brew.png", 5.99m,
            "A magical potion converted into a spellbinding donut! This Halloween delight is filled with a rich wild blackberry cream, coated in glossy dark chocolate glaze, and dusted with shimmering purple-and-green popping sugar topped with a colorful candy swirl.",
            new DonutMacros(380, 20, 153, 204)),
        CreateDonut(8, "Cookie Berry Crush", "cookie_berry_crush.png", 6.99m,
            "A sensational fusion of fruity richness and chocolatey crunch! This artisanal donut features a smooth blueberry cream filling, coated in a vibrant blueberry glaze, and topped with fresh blueberries, chocolate cookie crumbles, and a drizzle of white chocolate icing.",
            new DonutMacros(410, 20, 171, 212)),
        CreateDonut(15, "Mummy's Maple", "mummys_maple.png", 5.99m,
            "A spooktacular blend of sweet maple and playful design! This artisanal donut features a rich maple syrup filling, wrapped in a mummy-like white icing drizzle and finished with edible sugar eyes.",
            new DonutMacros(370, 18, 134, 219))
    ];

    private int GetInitialQuantity(string itemName)
    {
        var configuredQuantity = _options.InitialQuantities
            .FirstOrDefault(pair =>
                string.Equals(pair.Key, itemName, StringComparison.OrdinalIgnoreCase));
        var quantity = configuredQuantity.Key is null
            ? _options.DefaultInitialQuantity
            : configuredQuantity.Value;
        if (quantity < 0)
            throw new InvalidOperationException($"Initial stock for '{itemName}' cannot be negative.");

        return quantity;
    }

    private void ValidateConfiguredItems(IEnumerable<string> availableNames)
    {
        var knownNames = new HashSet<string>(availableNames, StringComparer.OrdinalIgnoreCase);
        var unknownName = _options.InitialQuantities.Keys.FirstOrDefault(name => !knownNames.Contains(name));
        if (unknownName is not null)
            throw new InvalidOperationException(
                $"Inventory:InitialQuantities contains unknown donut '{unknownName}'.");
    }

    private static DonutStockItem CreateDonut(
        int id,
        string name,
        string picture,
        decimal price,
        string description,
        DonutMacros macros,
        bool isFilled = true,
        bool isGlazed = true,
        decimal discount = 0) =>
        new()
        {
            DonutId = Guid.Parse($"11111111-1111-1111-1111-1111111111{id:00}"),
            Name = name,
            Description = description,
            Picture = picture,
            Price = price,
            Discount = discount,
            IsFilled = isFilled,
            IsGlazed = isGlazed,
            Macros = macros,
            AvailableQuantity = 100,
            ReservedQuantity = 0
        };

    private static DonutStockItem FromEntity(
        InventoryStockEntity entity,
        DonutMacros? macrosOverride = null) =>
        new()
        {
            DonutId = entity.DonutId,
            Name = entity.Name,
            Description = entity.Description,
            Picture = entity.Picture,
            Price = entity.Price,
            Discount = entity.Discount,
            IsFilled = entity.IsFilled,
            IsGlazed = entity.IsGlazed,
            Macros = macrosOverride ?? new DonutMacros(
                entity.Calories,
                entity.Protein,
                entity.Fat,
                entity.Carbs),
            InitialQuantity = entity.InitialQuantity,
            AvailableQuantity = entity.AvailableQuantity,
            ReservedQuantity = entity.ReservedQuantity,
            SimulateTransientFailure = entity.SimulateTransientFailure,
            SimulatePermanentFailure = entity.SimulatePermanentFailure
        };

    private static void CopyToEntity(DonutStockItem item, InventoryStockEntity entity)
    {
        entity.Name = item.Name;
        entity.Description = item.Description;
        entity.Picture = item.Picture;
        entity.Price = item.Price;
        entity.Discount = item.Discount;
        entity.IsFilled = item.IsFilled;
        entity.IsGlazed = item.IsGlazed;
        entity.Calories = item.Macros.Calories;
        entity.Protein = item.Macros.Protein;
        entity.Fat = item.Macros.Fat;
        entity.Carbs = item.Macros.Carbs;
        entity.InitialQuantity = item.InitialQuantity;
        entity.AvailableQuantity = item.AvailableQuantity;
        entity.ReservedQuantity = item.ReservedQuantity;
        entity.SimulateTransientFailure = item.SimulateTransientFailure;
        entity.SimulatePermanentFailure = item.SimulatePermanentFailure;
    }
}