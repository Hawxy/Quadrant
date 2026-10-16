using System.Runtime.CompilerServices;

namespace Quadrant.Codec.Av1;

public enum Av1ObuType : byte
{
    SequenceHeader = 1,
    TemporalDelimiter = 2,
    FrameHeader = 3,
    TileGroup = 4,
    Metadata = 5,
    Frame = 6,
    Padding = 15,
}

/// <summary>Sequence header fields this encoder varies. Everything else is coded with fixed defaults (see <see cref="Av1Obu.WriteSequenceHeader"/>).</summary>
public struct Av1SequenceHeader
{
    public uint MaxFrameWidth;
    public uint MaxFrameHeight;
    public byte SeqLevelIdx;
    public bool SeqTierHigh;
    public bool Use128x128Superblock;
    public bool EnableFilterIntra;
    public bool EnableIntraEdgeFilter;
    public bool EnableInterintraCompound;
    public bool EnableMaskedCompound;
    public bool EnableWarpedMotion;
    public bool EnableDualFilter;
    public bool EnableOrderHint;
    public bool EnableJntComp;
    public bool EnableRefFrameMvs;
    public byte OrderHintBits;
    public bool EnableSuperres;
    public bool EnableCdef;
    public bool EnableRestoration;
    public bool HighBitDepth;
    public bool ColorDescriptionPresent;
    public byte ColorPrimaries;
    public byte TransferCharacteristics;
    public byte MatrixCoefficients;
    public bool FullColorRange;
    public bool SeparateUvDeltaQ;
}

[InlineArray(7)]
public struct Av1RefFrameIndices
{
    private byte _element;
}

[InlineArray(8)]
public struct Av1RefOrderHints
{
    private byte _element;
}

[InlineArray(3)]
public struct Av1RestorationTypes
{
    private byte _element;
}

/// <summary>
/// Uncompressed frame header for a shown frame (no show_existing_frame, frame ids, superres, intrabc,
/// screen content tools, global motion or film grain).
/// </summary>
public struct Av1FrameHeader
{
    public D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE FrameType;
    public bool ErrorResilientMode;
    public bool DisableCdfUpdate;
    public uint OrderHint;
    public byte PrimaryRefFrame;
    public byte RefreshFrameFlags;
    public Av1RefFrameIndices RefFrameIdx;

    /// <summary>Order hint held by each reference slot, used for skip mode and error resilient signalling.</summary>
    public Av1RefOrderHints RefOrderHint;

    public uint FrameWidth;
    public uint FrameHeight;
    public bool AllowHighPrecisionMv;
    public D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS InterpolationFilter;
    public bool IsMotionModeSwitchable;
    public bool UseRefFrameMvs;
    public bool DisableFrameEndUpdateCdf;

    public bool UniformTileSpacing;
    public D3D12_VIDEO_ENCODER_AV1_PICTURE_CONTROL_SUBREGIONS_LAYOUT_DATA_TILES Tiles;
    public byte TileSizeBytes;

    public D3D12_VIDEO_ENCODER_CODEC_AV1_QUANTIZATION_CONFIG Quantization;
    public bool SegmentationEnabled;
    public D3D12_VIDEO_ENCODER_AV1_SEGMENTATION_CONFIG Segmentation;
    public D3D12_VIDEO_ENCODER_CODEC_AV1_QUANTIZATION_DELTA_CONFIG QuantizationDelta;
    public D3D12_VIDEO_ENCODER_CODEC_AV1_LOOP_FILTER_CONFIG LoopFilter;
    public D3D12_VIDEO_ENCODER_CODEC_AV1_LOOP_FILTER_DELTA_CONFIG LoopFilterDelta;
    public D3D12_VIDEO_ENCODER_AV1_CDEF_CONFIG Cdef;
    public Av1RestorationTypes RestorationTypes;
    public bool LrUnitShift;
    public bool LrUnitExtraShift;
    public bool LrUvShift;
    public D3D12_VIDEO_ENCODER_AV1_TX_MODE TxMode;
    public bool ReferenceSelect;
    public bool SkipModePresent;
    public bool AllowWarpedMotion;
    public bool ReducedTxSet;

    public readonly bool FrameIsIntra =>
        FrameType is D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE.D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE_KEY_FRAME
            or D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE.D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE_INTRA_ONLY_FRAME;
}
