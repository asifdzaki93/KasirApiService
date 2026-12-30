namespace KasirApiService.Core.Config;

/// <summary>
/// Menyediakan akses read-only ke pengaturan toko tambahan (ExtendedSettingsStore + Setting.ini)
/// bagi service inti seperti PosService dan PricingPromoService.
/// </summary>
public interface IExtendedSettingsProvider
{
    IReadOnlyDictionary<string, string> GetAll();
    bool GetBool(string key, bool fallback = false);
    decimal GetDecimal(string key, decimal fallback = 0m);
    string GetString(string key, string fallback = "");
}

