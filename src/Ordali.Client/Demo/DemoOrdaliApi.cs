using System.Net;
using Ordali.Client.Auth;
using Ordali.Client.Models;

namespace Ordali.Client.Demo;

/// <summary>
/// In-memory backend that follows the same rules as the API, so the web app can be tried
/// on GitHub Pages without a server. Data lives until the page is reloaded.
/// </summary>
public sealed partial class DemoOrdaliApi : IOrdaliApi
{
    private readonly Lock _lock = new();
    private readonly SessionState _session;
    private readonly TimeProvider _time;
    private readonly List<Product> _products;
    private readonly List<Location> _locations;
    private readonly List<StockLine> _stock;
    private readonly List<Movement> _movements = [];
    private readonly List<DemoReceipt> _receipts = [];
    private readonly List<UserProfile> _users;
    private readonly List<ProfileTemplate> _templates;
    private readonly List<(UserProfile Profile, DateTimeOffset DeletedAt, string DeletedBy)> _deletedUsers = [];
    private readonly Dictionary<Guid, string> _passwords = [];

    public DemoOrdaliApi(SessionState session, TimeProvider time)
    {
        _session = session;
        _time = time;
        _products = [.. DemoData.Products()];
        _locations = [.. DemoData.Locations()];
        _users = [.. DemoData.Users(time.GetUtcNow())];
        _templates = [.. DemoData.Templates()];
        _stock = [.. DemoData.Stock().Select(s => new StockLine(DemoData.ProductId(s.Product), DemoData.LocationId(s.Location), s.Lot, s.Quantity))];
        SeedMovements();
        SeedOrders();
        SeedCalendar();
        SeedDeliveryNotes();
    }

    public Task<LoginResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            var user = _users.FirstOrDefault(u => string.Equals(u.Email, request.Email, StringComparison.OrdinalIgnoreCase));
            if (user is null || request.Password != PasswordOf(user))
            {
                throw new ApiException(HttpStatusCode.Unauthorized, Text.Get("Email o contraseña incorrectos."));
            }

            if (!user.Active)
            {
                throw new ApiException(HttpStatusCode.Forbidden, Text.Get("Este perfil está desactivado. Habla con un administrador."));
            }

            var info = new UserInfo(user.Id, user.Name, user.Email, user.Category, user.Permissions);
            return Result(new LoginResponse($"demo-{user.Id:N}", _time.GetUtcNow().AddHours(8), info));
        }
    }

    public Task<UserInfo> GetMeAsync(CancellationToken cancellationToken = default)
    {
        var user = EnsureSignedIn();
        return Result(user);
    }

    // Like the API, permissions are read from the stored profile on every call, so an admin's
    // changes and deactivations apply straight away rather than at the next sign-in.
    private UserInfo EnsureSignedIn()
    {
        if (!_session.IsAuthenticated)
        {
            throw new ApiException(HttpStatusCode.Unauthorized, Text.Get("Tu sesión ha caducado. Vuelve a entrar."));
        }

        lock (_lock)
        {
            var profile = _users.FirstOrDefault(u => u.Id == _session.Current!.User.Id)
                ?? throw new ApiException(HttpStatusCode.Unauthorized, Text.Get("Tu sesión ha caducado. Vuelve a entrar."));
            return profile.Active
                ? new UserInfo(profile.Id, profile.Name, profile.Email, profile.Category, profile.Permissions)
                : throw new ApiException(HttpStatusCode.Forbidden, Text.Get("Este perfil está desactivado. Habla con un administrador."));
        }
    }

    private UserInfo Ensure(string permission)
    {
        var user = EnsureSignedIn();
        return user.Can(permission) ? user : throw Forbidden();
    }

    private UserInfo EnsureAdmin()
    {
        var user = EnsureSignedIn();
        return user.IsAdmin ? user : throw Forbidden();
    }

    private static ApiException Forbidden() => new(HttpStatusCode.Forbidden, Text.Get("No tienes permiso para esta acción."));

    private static ApiException Invalid(string field, string message) =>
        new(HttpStatusCode.BadRequest, message, new Dictionary<string, string[]> { [field] = [message] });

    private static Task<T> Result<T>(T value) => Task.FromResult(value);

    private sealed class DemoReceipt
    {
        public Guid Id { get; init; }

        public required string Code { get; init; }

        public string? Reference { get; init; }

        public Guid DockLocationId { get; init; }

        public required string UserName { get; init; }

        public DateTimeOffset CreatedAt { get; init; }

        public DateTimeOffset? CompletedAt { get; set; }

        public List<DemoReceiptLine> Lines { get; init; } = [];
    }

    private sealed class DemoReceiptLine
    {
        public Guid ProductId { get; init; }

        public string? Lot { get; init; }

        public decimal Quantity { get; set; }

        public decimal PutAway { get; set; }
    }

    private sealed class StockLine(Guid productId, Guid locationId, string? lot, decimal quantity)
    {
        public Guid ProductId { get; } = productId;

        public Guid LocationId { get; } = locationId;

        public string? Lot { get; } = lot;

        public decimal Quantity { get; set; } = quantity;
    }
}
