namespace Quadrant.Codec.Av1;

/// <summary>Picks the lowest AV1 level and tier (spec Annex A.3) that fits a stream, capped at what the encoder supports.</summary>
public static class Av1Level
{
    private readonly record struct Limits(
        D3D12_VIDEO_ENCODER_AV1_LEVELS Level,
        long MaxPicSize,
        uint MaxHSize,
        uint MaxVSize,
        long MaxDisplayRate,
        long MainMbps,
        long HighMbps);

    private static readonly Limits[] Table =
    [
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_2_0, 147_456, 2048, 1152, 4_423_680, 1, 0),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_2_1, 278_784, 2816, 1584, 8_363_520, 3, 0),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_3_0, 665_856, 4352, 2448, 19_975_680, 6, 0),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_3_1, 1_065_024, 5504, 3096, 31_950_720, 10, 0),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_4_0, 2_359_296, 6144, 3456, 70_778_880, 12, 30),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_4_1, 2_359_296, 6144, 3456, 141_557_760, 20, 50),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_5_0, 8_912_896, 8192, 4352, 267_386_880, 30, 100),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_5_1, 8_912_896, 8192, 4352, 534_773_760, 40, 160),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_5_2, 8_912_896, 8192, 4352, 1_069_547_520, 60, 240),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_5_3, 8_912_896, 8192, 4352, 1_069_547_520, 60, 240),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_6_0, 35_651_584, 16384, 8704, 1_069_547_520, 60, 240),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_6_1, 35_651_584, 16384, 8704, 2_139_095_040, 100, 480),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_6_2, 35_651_584, 16384, 8704, 4_278_190_080, 160, 800),
        new(D3D12_VIDEO_ENCODER_AV1_LEVELS.D3D12_VIDEO_ENCODER_AV1_LEVELS_6_3, 35_651_584, 16384, 8704, 4_278_190_080, 160, 800),
    ];

    public static D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS Select(uint width, uint height, double frameRate, long bitrateBps, D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS max)
    {
        var picSize = (long)width * height;
        var displayRate = (long)Math.Ceiling(picSize * frameRate);
        var mbps = (bitrateBps + 999_999) / 1_000_000;

        foreach (var limits in Table)
        {
            if (limits.Level > max.Level)
                break;

            if (picSize > limits.MaxPicSize || width > limits.MaxHSize || height > limits.MaxVSize || displayRate > limits.MaxDisplayRate)
                continue;

            if (mbps <= limits.MainMbps)
                return new() { Level = limits.Level, Tier = D3D12_VIDEO_ENCODER_AV1_TIER.D3D12_VIDEO_ENCODER_AV1_TIER_MAIN };

            var highTierAllowed = limits.Level < max.Level || max.Tier == D3D12_VIDEO_ENCODER_AV1_TIER.D3D12_VIDEO_ENCODER_AV1_TIER_HIGH;
            if (highTierAllowed && mbps <= limits.HighMbps)
                return new() { Level = limits.Level, Tier = D3D12_VIDEO_ENCODER_AV1_TIER.D3D12_VIDEO_ENCODER_AV1_TIER_HIGH };
        }

        return max;
    }
}
