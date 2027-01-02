namespace HPD.ML.Serialization.Zip;

using HPD.ML.Transforms;

/// <summary>Codecs for HPD.ML.Transforms. Constructor arguments are read in the order they were written.</summary>
internal static class TransformsCodecs
{
    public static void Register(ZipSerializer s)
    {
        // ── Categorical ────────────────────────────────────────
        s.Transform<OneHotEncodeTransform>("hpd.ml.one-hot-encode",
            (t, w) => { w.Write(t.ColumnName); w.WriteMap(t.KeyMapping); w.Write(t.OutputColumnName); },
            r => new OneHotEncodeTransform(r.ReadString(), r.ReadInt32Map(), r.ReadString()));
        s.Transform<ValueToKeyTransform>("hpd.ml.value-to-key",
            (t, w) => { w.Write(t.ColumnName); w.WriteMap(t.Mapping); w.WriteOptional(t.OutputColumnName); },
            r => new ValueToKeyTransform(r.ReadString(), r.ReadInt32Map(), r.ReadOptionalString()));
        s.Transform<KeyToValueTransform>("hpd.ml.key-to-value",
            (t, w) => { w.Write(t.ColumnName); w.WriteArray([.. t.KeyValues]); w.WriteOptional(t.OutputColumnName); },
            r => new KeyToValueTransform(r.ReadString(), r.ReadStringArray(), r.ReadOptionalString()));

        s.Transform<TargetEncodeTransform>("hpd.ml.target-encode",
            (t, w) =>
            {
                w.Write(t.ColumnName);
                w.WriteMap(t.Keys);
                w.WriteArray([.. t.Values]);
                w.Write(t.Missing);
                w.Write(t.Unknown);
                w.Write(t.OutputColumnName);
            },
            r => new TargetEncodeTransform(
                r.ReadString(), r.ReadInt32Map(), r.ReadSingleArray(), r.ReadSingle(), r.ReadSingle(), r.ReadString()));
        s.Parameters<TargetEncodeParameters>("hpd.ml.target-encode-parameters",
            (p, w) => { w.WriteMap(p.Keys); w.WriteArray([.. p.Values]); w.Write(p.Mean); },
            r => new TargetEncodeParameters(r.ReadInt32Map(), r.ReadSingleArray(), r.ReadSingle()));

        // ── Combining ──────────────────────────────────────────
        s.Transform<ConcatenateTransform>("hpd.ml.concatenate",
            (t, w) => { w.Write(t.OutputColumnName); w.WriteArray([.. t.InputColumnNames]); },
            r => new ConcatenateTransform(r.ReadString(), r.ReadStringArray()));

        // ── Normalization ──────────────────────────────────────
        s.Transform<MinMaxNormalizeTransform>("hpd.ml.min-max-normalize",
            (t, w) =>
            {
                w.Write(t.ColumnName);
                w.WriteArray([.. t.DataMin]);
                w.WriteArray([.. t.DataMax]);
                w.Write(t.ScaleMin);
                w.Write(t.ScaleMax);
                w.WriteOptional(t.OutputColumnName);
            },
            r => new MinMaxNormalizeTransform(
                r.ReadString(), r.ReadSingleArray(), r.ReadSingleArray(), r.ReadSingle(), r.ReadSingle(), r.ReadOptionalString()));
        s.Transform<MeanVarianceNormalizeTransform>("hpd.ml.mean-variance-normalize",
            (t, w) => { w.Write(t.ColumnName); w.WriteArray([.. t.Mean]); w.WriteArray([.. t.StdDev]); w.WriteOptional(t.OutputColumnName); },
            r => new MeanVarianceNormalizeTransform(r.ReadString(), r.ReadDoubleArray(), r.ReadDoubleArray(), r.ReadOptionalString()));
        s.Transform<BinNormalizeTransform>("hpd.ml.bin-normalize",
            (t, w) => { w.Write(t.ColumnName); WriteEdges(w, t.BinEdges); w.WriteOptional(t.OutputColumnName); },
            r => new BinNormalizeTransform(r.ReadString(), ReadEdges(r), r.ReadOptionalString()));

        // ── Component analysis ─────────────────────────────────
        s.Parameters<PcaParameters>("hpd.ml.pca-parameters",
            (p, w) =>
            {
                w.WriteArray(p.Mean);
                w.Write(p.Components.Length);
                foreach (var component in p.Components)
                    w.WriteArray(component);
                w.WriteArray(p.ExplainedVariance);
                w.WriteArray(p.ExplainedVarianceRatio);
            },
            r =>
            {
                var mean = r.ReadDoubleArray();
                var components = new double[r.ReadCount(sizeof(int))][];
                for (int i = 0; i < components.Length; i++)
                    components[i] = r.ReadDoubleArray();
                return new PcaParameters(mean, components, r.ReadDoubleArray(), r.ReadDoubleArray());
            });
        s.Transform<PcaTransform>("hpd.ml.pca",
            (t, w) => { w.Write(t.ColumnName); w.WriteParameters(t.Parameters); w.Write(t.Whiten); w.WriteOptional(t.OutputColumnName); },
            r => new PcaTransform(r.ReadString(), r.ReadParameters<PcaParameters>(), r.ReadBoolean(), r.ReadOptionalString()));

        // ── Missing values ─────────────────────────────────────
        s.Transform<MissingValueReplaceTransform>("hpd.ml.missing-value-replace",
            (t, w) => { w.Write(t.ColumnName); w.WriteScalar(t.Replacement.Value); },
            r => new MissingValueReplaceTransform(r.ReadString(), new ReplacementValue(r.ReadScalar())));
        s.Transform<MissingValueIndicateTransform>("hpd.ml.missing-value-indicate",
            (t, w) => { w.Write(t.ColumnName); w.Write(t.IndicatorColumnName); },
            r => new MissingValueIndicateTransform(r.ReadString(), r.ReadString()));
        s.Transform<MissingValueDropTransform>("hpd.ml.missing-value-drop",
            (t, w) => w.WriteArray([.. t.ColumnNames]),
            r => new MissingValueDropTransform(r.ReadStringArray()));

        // ── Conversion ─────────────────────────────────────────
        s.Transform<HashTransform>("hpd.ml.hash",
            (t, w) => { w.Write(t.ColumnName); w.Write(t.NumBits); w.Write(t.Seed); w.WriteOptional(t.OutputColumnName); },
            r => new HashTransform(r.ReadString(), r.ReadInt32(), r.ReadUInt32(), r.ReadOptionalString()));
        s.Transform<TypeConvertTransform>("hpd.ml.type-convert",
            (t, w) => { w.Write(t.ColumnName); w.WriteScalarType(t.TargetType); },
            r => new TypeConvertTransform(r.ReadString(), r.ReadScalarType()));

        // ── Text and feature selection ─────────────────────────
        s.Transform<TextFeaturizeTransform>("hpd.ml.text-featurize",
            (t, w) =>
            {
                w.Write(t.ColumnName);
                w.Write(t.OutputColumnName);
                w.WriteMap(t.FeatureIndex);
                w.WriteArray([.. t.IdfWeights]);
                w.Write(t.Options.CaseNormalize);
                w.Write(t.Options.RemoveStopWords);
                w.Write(t.Options.NgramMin);
                w.Write(t.Options.NgramMax);
                w.Write(t.Options.MaxFeatures);
                w.Write(new string(t.Options.Separators));
            },
            r => new TextFeaturizeTransform(
                r.ReadString(), r.ReadString(), r.ReadInt32Map(), r.ReadDoubleArray(),
                new TextFeaturizeOptions
                {
                    CaseNormalize = r.ReadBoolean(),
                    RemoveStopWords = r.ReadBoolean(),
                    NgramMin = r.ReadInt32(),
                    NgramMax = r.ReadInt32(),
                    MaxFeatures = r.ReadInt32(),
                    Separators = r.ReadString().ToCharArray()
                }));
        s.Transform<MutualInfoFeatureSelectionTransform>("hpd.ml.mutual-info-feature-selection",
            (t, w) => { w.Write(t.LabelColumn); w.WriteArray([.. t.SelectedColumns]); },
            r => new MutualInfoFeatureSelectionTransform(r.ReadString(), r.ReadStringArray()));

        // ── Learned parameters ─────────────────────────────────
        s.Parameters<OneHotParameters>("hpd.ml.one-hot-parameters",
            (p, w) => w.WriteMap(p.KeyMapping),
            r => new OneHotParameters(r.ReadInt32Map()));
        s.Parameters<NormalizationParameters>("hpd.ml.min-max-parameters",
            (p, w) => { w.WriteArray(p.Min); w.WriteArray(p.Max); },
            r => new NormalizationParameters(r.ReadSingleArray(), r.ReadSingleArray()));
        s.Parameters<MeanVarianceParameters>("hpd.ml.mean-variance-parameters",
            (p, w) => { w.WriteArray(p.Mean); w.WriteArray(p.StdDev); },
            r => new MeanVarianceParameters(r.ReadDoubleArray(), r.ReadDoubleArray()));
        s.Parameters<BinParameters>("hpd.ml.bin-parameters",
            (p, w) => WriteEdges(w, p.Edges),
            r => new BinParameters(ReadEdges(r)));
        s.Parameters<MissingValueParameters>("hpd.ml.missing-value-parameters",
            (p, w) => w.Write(p.Replacement),
            r => new MissingValueParameters(r.ReadSingle()));
        s.Parameters<TextFeaturizeParameters>("hpd.ml.text-featurize-parameters",
            (p, w) => { w.WriteMap(p.FeatureIndex); w.WriteArray(p.IdfWeights); },
            r => new TextFeaturizeParameters(r.ReadInt32Map(), r.ReadDoubleArray()));
        s.Parameters<MutualInfoParameters>("hpd.ml.mutual-info-parameters",
            (p, w) => w.WriteMap(p.FeatureScores),
            r => new MutualInfoParameters(r.ReadDoubleMap()));
    }

    private static void WriteEdges(ModelWriter w, IReadOnlyList<IReadOnlyList<float>> edges)
    {
        w.Write(edges.Count);
        foreach (var element in edges)
            w.WriteArray([.. element]);
    }

    private static float[][] ReadEdges(ModelReader r)
    {
        var edges = new float[r.ReadCount(sizeof(int))][];
        for (int i = 0; i < edges.Length; i++)
            edges[i] = r.ReadSingleArray();
        return edges;
    }
}
