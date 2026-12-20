using KasirApiService.Core.Models;

namespace KasirApiService.Core.Services;

public static class BulkPricingCalculator
{
    public static BulkPricingPreviewItem Calculate(
        string kodeBarang,
        string namaBarang,
        decimal hrgBeli,
        decimal oldHrgJual,
        string mode,
        decimal value,
        int roundingStep)
    {
        decimal rawNew = (mode?.Trim().ToLowerInvariant()) switch
        {
            "pct_jual" => oldHrgJual * (1m + value / 100m),
            "rp_jual" => oldHrgJual + value,
            "pct_beli" => hrgBeli * (1m + value / 100m),
            "set_margin" => hrgBeli > 0m ? hrgBeli * (1m + value / 100m) : oldHrgJual,
            _ => oldHrgJual
        };

        if (rawNew < 0m) rawNew = 0m;

        decimal newHrgJual = roundingStep > 0
            ? Math.Round(rawNew / roundingStep, MidpointRounding.AwayFromZero) * roundingStep
            : Math.Round(rawNew, 0, MidpointRounding.AwayFromZero);

        decimal oldMargin = hrgBeli > 0m ? Math.Round(((oldHrgJual - hrgBeli) / hrgBeli) * 100m, 2) : 0m;
        decimal newMargin = hrgBeli > 0m ? Math.Round(((newHrgJual - hrgBeli) / hrgBeli) * 100m, 2) : 0m;
        decimal deltaRp = newHrgJual - oldHrgJual;
        bool isBelowCost = hrgBeli > 0m && newHrgJual < hrgBeli;

        return new BulkPricingPreviewItem(
            KodeBarang: kodeBarang,
            NamaBarang: namaBarang,
            HrgBeli: hrgBeli,
            OldHrgJual: oldHrgJual,
            NewHrgJual: newHrgJual,
            DeltaRp: deltaRp,
            OldMargin: oldMargin,
            NewMargin: newMargin,
            IsBelowCost: isBelowCost);
    }
}

