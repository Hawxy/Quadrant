namespace Quadrant.Codec.Av1;

/// <summary>A tile's encoded bytes within a source buffer.</summary>
public readonly record struct Av1TileSlice(int Offset, int Length);

/// <summary>Writes AV1 open bitstream units with obu_size fields, following the syntax in AV1 spec section 5.</summary>
public static class Av1Obu
{
    public const int NumRefFrames = 8;
    public const int RefsPerFrame = 7;
    public const byte PrimaryRefNone = 7;
    public const byte AllFrames = 0xFF;

    private const int MaxHeaderPayloadBytes = 512;
    private const int FrameDimensionBits = 16;
    private const int MaxTileWidth = 4096;
    private const int MaxTileArea = 4096 * 2304;
    private const int MaxTileCols = 64;
    private const int MaxTileRows = 64;
    private const int MaxSegments = 8;
    private const int SegLvlMax = 8;

    private static ReadOnlySpan<byte> SegmentationFeatureBits => [8, 6, 6, 6, 6, 3, 0, 0];

    private static ReadOnlySpan<byte> SegmentationFeatureSigned => [1, 1, 1, 1, 1, 0, 0, 0];

    public static int WriteTemporalDelimiter(Span<byte> destination) => WriteObu(destination, Av1ObuType.TemporalDelimiter, []);

    public static int WriteSequenceHeader(Span<byte> destination, in Av1SequenceHeader seq)
    {
        Span<byte> payload = stackalloc byte[MaxHeaderPayloadBytes];
        var w = new Av1BitWriter(payload);

        w.WriteBits(0, 3);                 // seq_profile: Main
        w.WriteBool(false);                // still_picture
        w.WriteBool(false);                // reduced_still_picture_header
        w.WriteBool(false);                // timing_info_present_flag
        w.WriteBool(false);                // initial_display_delay_present_flag
        w.WriteBits(0, 5);                 // operating_points_cnt_minus_1
        w.WriteBits(0, 12);                // operating_point_idc[0]
        w.WriteBits(seq.SeqLevelIdx, 5);   // seq_level_idx[0]
        if (seq.SeqLevelIdx > 7)
            w.WriteBool(seq.SeqTierHigh);  // seq_tier[0]

        w.WriteBits(FrameDimensionBits - 1, 4);              // frame_width_bits_minus_1
        w.WriteBits(FrameDimensionBits - 1, 4);              // frame_height_bits_minus_1
        w.WriteBits(seq.MaxFrameWidth - 1, FrameDimensionBits);
        w.WriteBits(seq.MaxFrameHeight - 1, FrameDimensionBits);
        w.WriteBool(false);                                  // frame_id_numbers_present_flag
        w.WriteBool(seq.Use128x128Superblock);
        w.WriteBool(seq.EnableFilterIntra);
        w.WriteBool(seq.EnableIntraEdgeFilter);
        w.WriteBool(seq.EnableInterintraCompound);
        w.WriteBool(seq.EnableMaskedCompound);
        w.WriteBool(seq.EnableWarpedMotion);
        w.WriteBool(seq.EnableDualFilter);
        w.WriteBool(seq.EnableOrderHint);
        if (seq.EnableOrderHint)
        {
            w.WriteBool(seq.EnableJntComp);
            w.WriteBool(seq.EnableRefFrameMvs);
        }

        // seq_choose_screen_content_tools = 0, seq_force_screen_content_tools = 0 (so seq_force_integer_mv is SELECT).
        w.WriteBool(false);
        w.WriteBool(false);
        if (seq.EnableOrderHint)
            w.WriteBits((uint)seq.OrderHintBits - 1, 3);

        w.WriteBool(seq.EnableSuperres);
        w.WriteBool(seq.EnableCdef);
        w.WriteBool(seq.EnableRestoration);

        // color_config() for profile 0 (4:2:0).
        w.WriteBool(seq.HighBitDepth);
        w.WriteBool(false);                                  // mono_chrome
        w.WriteBool(seq.ColorDescriptionPresent);
        if (seq.ColorDescriptionPresent)
        {
            w.WriteBits(seq.ColorPrimaries, 8);
            w.WriteBits(seq.TransferCharacteristics, 8);
            w.WriteBits(seq.MatrixCoefficients, 8);
        }

        w.WriteBool(seq.FullColorRange);
        w.WriteBits(0, 2);                                   // chroma_sample_position: CSP_UNKNOWN
        w.WriteBool(seq.SeparateUvDeltaQ);
        w.WriteBool(false);                                  // film_grain_params_present
        w.WriteTrailingBits();

        return WriteObu(destination, Av1ObuType.SequenceHeader, w.Written);
    }

    public static int WriteFrameHeader(Span<byte> destination, in Av1SequenceHeader seq, in Av1FrameHeader frame)
    {
        Span<byte> payload = stackalloc byte[MaxHeaderPayloadBytes];
        var w = new Av1BitWriter(payload);
        WriteUncompressedHeader(ref w, seq, frame);
        w.WriteTrailingBits();
        return WriteObu(destination, Av1ObuType.FrameHeader, w.Written);
    }

    /// <summary>Smallest tile_size_bytes able to code every tile size in the group.</summary>
    public static byte TileSizeBytesFor(ReadOnlySpan<Av1TileSlice> tiles)
    {
        var max = 1;
        for (var i = 0; i < tiles.Length - 1; i++)
            max = Math.Max(max, tiles[i].Length);

        return (max - 1) switch
        {
            < 1 << 8 => 1,
            < 1 << 16 => 2,
            < 1 << 24 => 3,
            _ => 4,
        };
    }

    /// <summary>Writes one tile group OBU holding every tile of the frame.</summary>
    public static int WriteTileGroup(Span<byte> destination, ReadOnlySpan<byte> source, ReadOnlySpan<Av1TileSlice> tiles, int tileSizeBytes)
    {
        // tile_start_and_end_present_flag plus byte_alignment() takes one byte when there is more than one tile.
        var prefixBytes = tiles.Length > 1 ? 1 : 0;
        long payloadSize = prefixBytes + ((long)(tiles.Length - 1) * tileSizeBytes);
        foreach (var tile in tiles)
            payloadSize += tile.Length;

        var position = WriteObuHeader(destination, Av1ObuType.TileGroup, (ulong)payloadSize);
        if (prefixBytes != 0)
            destination[position++] = 0;

        for (var i = 0; i < tiles.Length; i++)
        {
            var tile = tiles[i];
            if (i != tiles.Length - 1)
            {
                var sizeMinus1 = (uint)(tile.Length - 1);
                for (var b = 0; b < tileSizeBytes; b++)
                    destination[position++] = (byte)(sizeMinus1 >> (8 * b));
            }

            source.Slice(tile.Offset, tile.Length).CopyTo(destination[position..]);
            position += tile.Length;
        }

        return position;
    }

    private static int WriteObu(Span<byte> destination, Av1ObuType type, ReadOnlySpan<byte> payload)
    {
        var position = WriteObuHeader(destination, type, (ulong)payload.Length);
        payload.CopyTo(destination[position..]);
        return position + payload.Length;
    }

    private static int WriteObuHeader(Span<byte> destination, Av1ObuType type, ulong payloadSize)
    {
        // obu_forbidden_bit 0, obu_type, obu_extension_flag 0, obu_has_size_field 1, obu_reserved_1bit 0.
        destination[0] = (byte)(((int)type << 3) | 0x02);
        var w = new Av1BitWriter(destination.Slice(1, Av1BitWriter.Leb128Size(payloadSize)));
        w.WriteLeb128(payloadSize);
        return 1 + w.ByteCount;
    }

    private static void WriteUncompressedHeader(ref Av1BitWriter w, in Av1SequenceHeader seq, in Av1FrameHeader frame)
    {
        var frameIsIntra = frame.FrameIsIntra;
        var isKeyFrame = frame.FrameType == D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE.D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE_KEY_FRAME;
        var isSwitchFrame = frame.FrameType == D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE.D3D12_VIDEO_ENCODER_AV1_FRAME_TYPE_SWITCH_FRAME;
        var orderHintBits = seq.EnableOrderHint ? seq.OrderHintBits : 0;

        w.WriteBool(false);                              // show_existing_frame
        w.WriteBits((uint)frame.FrameType, 2);
        w.WriteBool(true);                               // show_frame

        var errorResilient = frame.ErrorResilientMode || isSwitchFrame || isKeyFrame;
        if (!isSwitchFrame && !isKeyFrame)
            w.WriteBool(errorResilient);

        w.WriteBool(frame.DisableCdfUpdate);
        if (!isSwitchFrame)
            w.WriteBool(false);                          // frame_size_override_flag

        w.WriteBits(frame.OrderHint, orderHintBits);
        if (!frameIsIntra && !errorResilient)
            w.WriteBits(frame.PrimaryRefFrame, 3);

        var refreshFrameFlags = isSwitchFrame || isKeyFrame ? AllFrames : frame.RefreshFrameFlags;
        if (!isSwitchFrame && !isKeyFrame)
            w.WriteBits(refreshFrameFlags, 8);

        if ((!frameIsIntra || refreshFrameFlags != AllFrames) && errorResilient && seq.EnableOrderHint)
        {
            for (var i = 0; i < NumRefFrames; i++)
                w.WriteBits(frame.RefOrderHint[i], orderHintBits);
        }

        if (frameIsIntra)
        {
            WriteFrameSize(ref w, seq);
            w.WriteBool(false);                          // render_and_frame_size_different
        }
        else
        {
            if (seq.EnableOrderHint)
                w.WriteBool(false);                      // frame_refs_short_signaling

            for (var i = 0; i < RefsPerFrame; i++)
                w.WriteBits(frame.RefFrameIdx[i], 3);

            WriteFrameSize(ref w, seq);
            w.WriteBool(false);                          // render_and_frame_size_different
            w.WriteBool(frame.AllowHighPrecisionMv);     // force_integer_mv is 0 without screen content tools

            var switchable = frame.InterpolationFilter == D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS.D3D12_VIDEO_ENCODER_AV1_INTERPOLATION_FILTERS_SWITCHABLE;
            w.WriteBool(switchable);
            if (!switchable)
                w.WriteBits((uint)frame.InterpolationFilter, 2);

            w.WriteBool(frame.IsMotionModeSwitchable);
            if (!errorResilient && seq.EnableRefFrameMvs)
                w.WriteBool(frame.UseRefFrameMvs);
        }

        if (!frame.DisableCdfUpdate)
            w.WriteBool(frame.DisableFrameEndUpdateCdf);

        WriteTileInfo(ref w, seq, frame);

        WriteQuantizationParams(ref w, seq, frame.Quantization);
        WriteSegmentationParams(ref w, frame);
        var codedLossless = IsCodedLossless(frame);

        var deltaQPresent = frame.Quantization.BaseQIndex > 0 && frame.QuantizationDelta.DeltaQPresent != 0;
        if (frame.Quantization.BaseQIndex > 0)
            w.WriteBool(deltaQPresent);

        if (deltaQPresent)
        {
            w.WriteBits(frame.QuantizationDelta.DeltaQRes, 2);
            w.WriteBool(frame.LoopFilterDelta.DeltaLFPresent != 0);
            if (frame.LoopFilterDelta.DeltaLFPresent != 0)
            {
                w.WriteBits(frame.LoopFilterDelta.DeltaLFRes, 2);
                w.WriteBool(frame.LoopFilterDelta.DeltaLFMulti != 0);
            }
        }

        if (!codedLossless)
        {
            WriteLoopFilterParams(ref w, frame.LoopFilter);
            if (seq.EnableCdef)
                WriteCdefParams(ref w, frame.Cdef);
        }

        // AllLossless equals CodedLossless without superres.
        if (!codedLossless && seq.EnableRestoration)
            WriteLoopRestorationParams(ref w, seq, frame);

        if (!codedLossless)
            w.WriteBool(frame.TxMode == D3D12_VIDEO_ENCODER_AV1_TX_MODE.D3D12_VIDEO_ENCODER_AV1_TX_MODE_SELECT);

        if (!frameIsIntra)
            w.WriteBool(frame.ReferenceSelect);

        if (SkipModeAllowed(seq, frame))
            w.WriteBool(frame.SkipModePresent);

        if (!frameIsIntra && !errorResilient && seq.EnableWarpedMotion)
            w.WriteBool(frame.AllowWarpedMotion);

        w.WriteBool(frame.ReducedTxSet);

        if (!frameIsIntra)
        {
            for (var i = 0; i < RefsPerFrame; i++)
                w.WriteBool(false);                      // is_global
        }
    }

    private static void WriteFrameSize(ref Av1BitWriter w, in Av1SequenceHeader seq)
    {
        // frame_size_override_flag is 0, so only superres_params() is coded.
        if (seq.EnableSuperres)
            w.WriteBool(false);                          // use_superres
    }

    private static void WriteTileInfo(ref Av1BitWriter w, in Av1SequenceHeader seq, in Av1FrameHeader frame)
    {
        var miCols = 2 * ((frame.FrameWidth + 7) >> 3);
        var miRows = 2 * ((frame.FrameHeight + 7) >> 3);
        var sbShift = seq.Use128x128Superblock ? 5 : 4;
        var sbCols = (miCols + (1u << sbShift) - 1) >> sbShift;
        var sbRows = (miRows + (1u << sbShift) - 1) >> sbShift;
        var sbSize = sbShift + 2;
        var maxTileWidthSb = (uint)MaxTileWidth >> sbSize;
        var maxTileAreaSb = (uint)MaxTileArea >> (2 * sbSize);
        var minLog2TileCols = TileLog2(maxTileWidthSb, sbCols);
        var maxLog2TileCols = TileLog2(1, Math.Min(sbCols, MaxTileCols));
        var maxLog2TileRows = TileLog2(1, Math.Min(sbRows, MaxTileRows));
        var minLog2Tiles = Math.Max(minLog2TileCols, TileLog2(maxTileAreaSb, sbRows * sbCols));

        int tileColsLog2, tileRowsLog2;
        w.WriteBool(frame.UniformTileSpacing);
        if (frame.UniformTileSpacing)
        {
            tileColsLog2 = TileLog2(1, (uint)frame.Tiles.ColCount);
            for (var i = minLog2TileCols; i < tileColsLog2; i++)
                w.WriteBool(true);                       // increment_tile_cols_log2
            if (tileColsLog2 < maxLog2TileCols)
                w.WriteBool(false);

            var minLog2TileRows = Math.Max(minLog2Tiles - tileColsLog2, 0);
            tileRowsLog2 = TileLog2(1, (uint)frame.Tiles.RowCount);
            for (var i = minLog2TileRows; i < tileRowsLog2; i++)
                w.WriteBool(true);                       // increment_tile_rows_log2
            if (tileRowsLog2 < maxLog2TileRows)
                w.WriteBool(false);
        }
        else
        {
            uint widestTileSb = 0;
            uint startSb = 0;
            for (var i = 0; startSb < sbCols; i++)
            {
                var sizeSb = (uint)frame.Tiles.ColWidths[i];
                w.WriteNonSymmetric(sizeSb - 1, Math.Min(sbCols - startSb, maxTileWidthSb));
                widestTileSb = Math.Max(widestTileSb, sizeSb);
                startSb += sizeSb;
            }

            var areaSb = minLog2Tiles > 0 ? (sbRows * sbCols) >> (minLog2Tiles + 1) : sbRows * sbCols;
            var maxTileHeightSb = Math.Max(areaSb / widestTileSb, 1);
            startSb = 0;
            for (var i = 0; startSb < sbRows; i++)
            {
                var sizeSb = (uint)frame.Tiles.RowHeights[i];
                w.WriteNonSymmetric(sizeSb - 1, Math.Min(sbRows - startSb, maxTileHeightSb));
                startSb += sizeSb;
            }

            tileColsLog2 = TileLog2(1, (uint)frame.Tiles.ColCount);
            tileRowsLog2 = TileLog2(1, (uint)frame.Tiles.RowCount);
        }

        if (tileColsLog2 > 0 || tileRowsLog2 > 0)
        {
            w.WriteBits(frame.Tiles.ContextUpdateTileId, tileRowsLog2 + tileColsLog2);
            w.WriteBits((uint)frame.TileSizeBytes - 1, 2);
        }
    }

    private static void WriteSegmentationParams(ref Av1BitWriter w, in Av1FrameHeader frame)
    {
        w.WriteBool(frame.SegmentationEnabled);
        if (!frame.SegmentationEnabled)
            return;

        ref readonly var seg = ref frame.Segmentation;
        var updateData = true;
        if (frame.PrimaryRefFrame != PrimaryRefNone)
        {
            w.WriteBool(seg.UpdateMap != 0);             // segmentation_update_map
            if (seg.UpdateMap != 0)
                w.WriteBool(seg.TemporalUpdate != 0);    // segmentation_temporal_update

            updateData = seg.UpdateData != 0;
            w.WriteBool(updateData);                     // segmentation_update_data
        }

        if (!updateData)
            return;

        for (var i = 0; i < MaxSegments; i++)
        {
            ref readonly var segment = ref seg.SegmentsData[i];
            for (var j = 0; j < SegLvlMax; j++)
            {
                var enabled = (segment.EnabledFeatures & (1UL << j)) != 0;
                w.WriteBool(enabled);                    // feature_enabled
                if (!enabled)
                    continue;

                if (SegmentationFeatureSigned[j] != 0)
                    w.WriteSigned(segment.FeatureValue[j], 1 + SegmentationFeatureBits[j]);
                else
                    w.WriteBits((ulong)segment.FeatureValue[j], SegmentationFeatureBits[j]);
            }
        }
    }

    /// <summary>CodedLossless (spec 7.12.2): every segment has an effective qindex of 0 and no DC/AC deltas.</summary>
    private static bool IsCodedLossless(in Av1FrameHeader frame)
    {
        ref readonly var q = ref frame.Quantization;
        if (q.YDCDeltaQ != 0 || q.UDCDeltaQ != 0 || q.UACDeltaQ != 0 || q.VDCDeltaQ != 0 || q.VACDeltaQ != 0)
            return false;

        if (!frame.SegmentationEnabled)
            return q.BaseQIndex == 0;

        for (var i = 0; i < MaxSegments; i++)
        {
            ref readonly var segment = ref frame.Segmentation.SegmentsData[i];
            var qindex = (long)q.BaseQIndex;
            if ((segment.EnabledFeatures & 1) != 0)
                qindex = Math.Clamp(qindex + segment.FeatureValue[0], 0, 255);

            if (qindex != 0)
                return false;
        }

        return true;
    }

    private static void WriteQuantizationParams(ref Av1BitWriter w, in Av1SequenceHeader seq, in D3D12_VIDEO_ENCODER_CODEC_AV1_QUANTIZATION_CONFIG q)
    {
        w.WriteBits(q.BaseQIndex, 8);
        WriteDeltaQ(ref w, q.YDCDeltaQ);

        var diffUvDelta = q.UDCDeltaQ != q.VDCDeltaQ || q.UACDeltaQ != q.VACDeltaQ;
        if (diffUvDelta && !seq.SeparateUvDeltaQ)
            throw new InvalidOperationException("Encoder chose different U and V delta Q without separate_uv_delta_q.");

        if (seq.SeparateUvDeltaQ)
            w.WriteBool(diffUvDelta);

        WriteDeltaQ(ref w, q.UDCDeltaQ);
        WriteDeltaQ(ref w, q.UACDeltaQ);
        if (diffUvDelta)
        {
            WriteDeltaQ(ref w, q.VDCDeltaQ);
            WriteDeltaQ(ref w, q.VACDeltaQ);
        }

        w.WriteBool(q.UsingQMatrix != 0);
        if (q.UsingQMatrix != 0)
        {
            w.WriteBits(q.QMY, 4);
            w.WriteBits(q.QMU, 4);
            if (seq.SeparateUvDeltaQ)
                w.WriteBits(q.QMV, 4);
        }
    }

    private static void WriteDeltaQ(ref Av1BitWriter w, long delta)
    {
        w.WriteBool(delta != 0);                         // delta_coded
        if (delta != 0)
            w.WriteSigned(delta, 7);
    }

    private static void WriteLoopFilterParams(ref Av1BitWriter w, in D3D12_VIDEO_ENCODER_CODEC_AV1_LOOP_FILTER_CONFIG lf)
    {
        w.WriteBits(lf.LoopFilterLevel[0], 6);
        w.WriteBits(lf.LoopFilterLevel[1], 6);
        if (lf.LoopFilterLevel[0] != 0 || lf.LoopFilterLevel[1] != 0)
        {
            w.WriteBits(lf.LoopFilterLevelU, 6);
            w.WriteBits(lf.LoopFilterLevelV, 6);
        }

        w.WriteBits(lf.LoopFilterSharpnessLevel, 3);
        w.WriteBool(lf.LoopFilterDeltaEnabled != 0);
        if (lf.LoopFilterDeltaEnabled == 0)
            return;

        var update = lf.UpdateRefDelta != 0 || lf.UpdateModeDelta != 0;
        w.WriteBool(update);                             // loop_filter_delta_update
        if (!update)
            return;

        for (var i = 0; i < NumRefFrames; i++)
        {
            w.WriteBool(lf.UpdateRefDelta != 0);         // update_ref_delta
            if (lf.UpdateRefDelta != 0)
                w.WriteSigned(lf.RefDeltas[i], 7);
        }

        for (var i = 0; i < 2; i++)
        {
            w.WriteBool(lf.UpdateModeDelta != 0);        // update_mode_delta
            if (lf.UpdateModeDelta != 0)
                w.WriteSigned(lf.ModeDeltas[i], 7);
        }
    }

    private static void WriteCdefParams(ref Av1BitWriter w, in D3D12_VIDEO_ENCODER_AV1_CDEF_CONFIG cdef)
    {
        w.WriteBits(cdef.CdefDampingMinus3, 2);
        w.WriteBits(cdef.CdefBits, 2);
        for (var i = 0; i < 1 << (int)cdef.CdefBits; i++)
        {
            w.WriteBits(cdef.CdefYPriStrength[i], 4);
            w.WriteBits(CodedSecondaryStrength(cdef.CdefYSecStrength[i]), 2);
            w.WriteBits(cdef.CdefUVPriStrength[i], 4);
            w.WriteBits(CodedSecondaryStrength(cdef.CdefUVSecStrength[i]), 2);
        }
    }

    // A decoded secondary strength of 4 is coded as 3 (spec 5.9.19).
    private static ulong CodedSecondaryStrength(ulong strength) => strength == 4 ? 3 : strength;

    private static void WriteLoopRestorationParams(ref Av1BitWriter w, in Av1SequenceHeader seq, in Av1FrameHeader frame)
    {
        var usesLr = false;
        var usesChromaLr = false;
        for (var i = 0; i < 3; i++)
        {
            var type = frame.RestorationTypes[i];
            w.WriteBits(type, 2);
            usesLr |= type != 0;
            usesChromaLr |= i > 0 && type != 0;
        }

        if (!usesLr)
            return;

        w.WriteBool(frame.LrUnitShift);
        if (!seq.Use128x128Superblock && frame.LrUnitShift)
            w.WriteBool(frame.LrUnitExtraShift);

        if (usesChromaLr)
            w.WriteBool(frame.LrUvShift);
    }

    private static bool SkipModeAllowed(in Av1SequenceHeader seq, in Av1FrameHeader frame)
    {
        if (frame.FrameIsIntra || !frame.ReferenceSelect || !seq.EnableOrderHint)
            return false;

        int forwardIdx = -1, backwardIdx = -1, forwardHint = 0, backwardHint = 0;
        for (var i = 0; i < RefsPerFrame; i++)
        {
            int refHint = frame.RefOrderHint[frame.RefFrameIdx[i]];
            if (RelativeDistance(seq, refHint, (int)frame.OrderHint) < 0)
            {
                if (forwardIdx < 0 || RelativeDistance(seq, refHint, forwardHint) > 0)
                {
                    forwardIdx = i;
                    forwardHint = refHint;
                }
            }
            else if (RelativeDistance(seq, refHint, (int)frame.OrderHint) > 0)
            {
                if (backwardIdx < 0 || RelativeDistance(seq, refHint, backwardHint) < 0)
                {
                    backwardIdx = i;
                    backwardHint = refHint;
                }
            }
        }

        if (forwardIdx < 0)
            return false;

        if (backwardIdx >= 0)
            return true;

        for (var i = 0; i < RefsPerFrame; i++)
        {
            int refHint = frame.RefOrderHint[frame.RefFrameIdx[i]];
            if (RelativeDistance(seq, refHint, forwardHint) < 0)
                return true;
        }

        return false;
    }

    private static int RelativeDistance(in Av1SequenceHeader seq, int a, int b)
    {
        var diff = a - b;
        var m = 1 << (seq.OrderHintBits - 1);
        return (diff & (m - 1)) - (diff & m);
    }

    private static int TileLog2(uint blockSize, uint target)
    {
        var k = 0;
        while ((blockSize << k) < target)
            k++;

        return k;
    }
}
