namespace Contactor.Web.Persistence;

/// <summary>
/// The installation itself: how people reach the app and sign in, its language, and whether the setup guide has been done. One row;
/// while it doesn't exist every page opens on the setup guide. The board is a <see cref="Board"/>.
/// </summary>
public sealed class Installation
{
    public const int SingletonId = 1;
    public const int MethodTypeMaxLength = 32;
    public const int LanguageMaxLength = 16;

    public int Id { get; set; } = SingletonId;

    /// <summary>
    /// How people reach the app, by its id in the catalogue of ways in (e.g. <c>cloudflare</c>). Null: not chosen yet.
    /// The migration that made it so gave installations already in use Cloudflare Tunnel, which they all had.
    /// </summary>
    public string? AccessType { get; set; }

    /// <summary>
    /// How people sign in, by its id in the catalogue of sign-in methods (e.g. <c>cloudflare-access</c>). Null: not
    /// chosen yet; the app is then in setup mode. The migration that made it so gave
    /// installations already in use Cloudflare Access, which they all had.
    /// </summary>
    public string? SignInType { get; set; }

    /// <summary>When the setup guide was finished; null while every page should open on it.</summary>
    public DateTime? SetupDoneUtc { get; set; }

    /// <summary>
    /// The app's one language for everyone, by its code in the catalogue of languages (e.g. <c>en</c>). Null: not
    /// chosen, so English.
    /// </summary>
    public string? Language { get; set; }

    /// <summary>
    /// Where the installation is, for schedules that follow sunrise and sunset (Issue #652): the GeoNames id of the
    /// city chosen in the app's list (<c>CityIndex</c>), or null for coordinates typed in, or no location.
    /// </summary>
    public int? LocationCityId { get; set; }

    /// <summary>The location's latitude in degrees, north positive (−90 to 90); null: no location.</summary>
    public double? Latitude { get; set; }

    /// <summary>The location's longitude in degrees, east positive (−180 to 180); null: no location.</summary>
    public double? Longitude { get; set; }
}
