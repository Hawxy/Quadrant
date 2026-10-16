namespace Quadrant.Codec.Av1;

/// <summary>What a D3D12 video device reports for AV1 Main profile encoding.</summary>
public sealed class Av1EncoderCapabilities
{
    private static readonly D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE[] RateControlModes =
    [
        D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE.D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CQP,
        D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE.D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_CBR,
        D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE.D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_VBR,
        D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE.D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_QVBR,
        D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE.D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE_ABSOLUTE_QP_MAP,
    ];

    public bool CodecSupported { get; private init; }

    public bool MainProfileSupported { get; private init; }

    public D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS MinLevel { get; private init; }

    public D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS MaxLevel { get; private init; }

    public D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS SupportedFeatures { get; private init; }

    public D3D12_VIDEO_ENCODER_AV1_FEATURE_FLAGS RequiredFeatures { get; private init; }

    public D3D12_VIDEO_ENCODER_AV1_POST_ENCODE_VALUES_FLAGS PostEncodeValues { get; private init; }

    public uint MaxTemporalLayers { get; private init; }

    public bool Nv12Input { get; private init; }

    public bool P010Input { get; private init; }

    public IReadOnlyList<D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE> SupportedRateControlModes { get; private init; } = [];

    public bool RowIntraRefresh { get; private init; }

    public IReadOnlyList<D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE> SupportedSubregionModes { get; private init; } = [];

    public static unsafe Av1EncoderCapabilities Probe(ID3D12VideoDevice video)
    {
        const D3D12_VIDEO_ENCODER_CODEC av1 = D3D12_VIDEO_ENCODER_CODEC.D3D12_VIDEO_ENCODER_CODEC_AV1;

        var codec = new D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC { Codec = av1 };
        if (!Check(video, D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_CODEC, ref codec) || !codec.IsSupported)
            return new Av1EncoderCapabilities();

        var profile = D3D12_VIDEO_ENCODER_AV1_PROFILE.D3D12_VIDEO_ENCODER_AV1_PROFILE_MAIN;
        var profileDesc = new D3D12_VIDEO_ENCODER_PROFILE_DESC { DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_PROFILE) };
        profileDesc.Anonymous.pAV1Profile = (nint)(&profile);

        D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS minLevel = default, maxLevel = default;
        var profileLevel = new D3D12_FEATURE_DATA_VIDEO_ENCODER_PROFILE_LEVEL
        {
            Codec = av1,
            Profile = profileDesc,
            MinSupportedLevel = LevelSetting(&minLevel),
            MaxSupportedLevel = LevelSetting(&maxLevel),
        };
        if (!Check(video, D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_PROFILE_LEVEL, ref profileLevel) || !profileLevel.IsSupported)
            return new Av1EncoderCapabilities { CodecSupported = true };

        D3D12_VIDEO_ENCODER_AV1_CODEC_CONFIGURATION_SUPPORT av1Support = default;
        var configSupport = new D3D12_FEATURE_DATA_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT { Codec = av1, Profile = profileDesc };
        configSupport.CodecSupportLimits.DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_CODEC_CONFIGURATION_SUPPORT);
        configSupport.CodecSupportLimits.Anonymous.pAV1Support = (nint)(&av1Support);
        var configOk = Check(video, D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_CODEC_CONFIGURATION_SUPPORT, ref configSupport) && configSupport.IsSupported;

        var rateControl = new List<D3D12_VIDEO_ENCODER_RATE_CONTROL_MODE>();
        foreach (var mode in RateControlModes)
        {
            var data = new D3D12_FEATURE_DATA_VIDEO_ENCODER_RATE_CONTROL_MODE { Codec = av1, RateControlMode = mode };
            if (Check(video, D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_RATE_CONTROL_MODE, ref data) && data.IsSupported)
                rateControl.Add(mode);
        }

        var intraRefresh = new D3D12_FEATURE_DATA_VIDEO_ENCODER_INTRA_REFRESH_MODE
        {
            Codec = av1,
            Profile = profileDesc,
            Level = LevelSetting(&maxLevel),
            IntraRefreshMode = D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE.D3D12_VIDEO_ENCODER_INTRA_REFRESH_MODE_ROW_BASED,
        };
        var rowIntraRefresh = Check(video, D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_INTRA_REFRESH_MODE, ref intraRefresh) && intraRefresh.IsSupported;

        var subregionModes = new List<D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE>();
        foreach (var mode in Enum.GetValues<D3D12_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE>())
        {
            var data = new D3D12_FEATURE_DATA_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE
            {
                Codec = av1,
                Profile = profileDesc,
                Level = LevelSetting(&maxLevel),
                SubregionMode = mode,
            };
            if (Check(video, D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_FRAME_SUBREGION_LAYOUT_MODE, ref data) && data.IsSupported)
                subregionModes.Add(mode);
        }

        return new Av1EncoderCapabilities
        {
            CodecSupported = true,
            MainProfileSupported = true,
            MinLevel = minLevel,
            MaxLevel = maxLevel,
            SupportedFeatures = configOk ? av1Support.SupportedFeatureFlags : default,
            RequiredFeatures = configOk ? av1Support.RequiredFeatureFlags : default,
            PostEncodeValues = configOk ? av1Support.PostEncodeValuesFlags : default,
            MaxTemporalLayers = configOk ? av1Support.MaxTemporalLayers : 0,
            Nv12Input = SupportsInput(video, profileDesc, DXGI_FORMAT.DXGI_FORMAT_NV12),
            P010Input = SupportsInput(video, profileDesc, DXGI_FORMAT.DXGI_FORMAT_P010),
            SupportedRateControlModes = rateControl,
            RowIntraRefresh = rowIntraRefresh,
            SupportedSubregionModes = subregionModes,
        };
    }

    private static unsafe D3D12_VIDEO_ENCODER_LEVEL_SETTING LevelSetting(D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS* level)
    {
        var setting = new D3D12_VIDEO_ENCODER_LEVEL_SETTING { DataSize = (uint)sizeof(D3D12_VIDEO_ENCODER_AV1_LEVEL_TIER_CONSTRAINTS) };
        setting.Anonymous.pAV1LevelSetting = (nint)level;
        return setting;
    }

    private static bool SupportsInput(ID3D12VideoDevice video, D3D12_VIDEO_ENCODER_PROFILE_DESC profile, DXGI_FORMAT format)
    {
        var data = new D3D12_FEATURE_DATA_VIDEO_ENCODER_INPUT_FORMAT
        {
            Codec = D3D12_VIDEO_ENCODER_CODEC.D3D12_VIDEO_ENCODER_CODEC_AV1,
            Profile = profile,
            Format = format,
        };
        return Check(video, D3D12_FEATURE_VIDEO.D3D12_FEATURE_VIDEO_ENCODER_INPUT_FORMAT, ref data) && data.IsSupported;
    }

    private static unsafe bool Check<T>(ID3D12VideoDevice video, D3D12_FEATURE_VIDEO feature, ref T data)
        where T : unmanaged
    {
        fixed (T* p = &data)
            return video.CheckFeatureSupport(feature, (nint)p, (uint)sizeof(T)).IsSuccess;
    }
}
