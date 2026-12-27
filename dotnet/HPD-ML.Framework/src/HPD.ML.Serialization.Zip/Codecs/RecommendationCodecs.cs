namespace HPD.ML.Serialization.Zip;

using HPD.ML.Recommendation;

internal static class RecommendationCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Parameters<MatrixFactorizationParameters>("hpd.ml.matrix-factorization-parameters",
            (p, w) =>
            {
                WriteShared(p, w);
                w.Write(p.Average);
                w.WriteArray(p.UserBiases);
                w.WriteArray(p.ItemBiases);
            },
            r =>
            {
                var (users, items, factorCount, userFactors, itemFactors, seenStarts, seenItems) = ReadShared(r);
                return new MatrixFactorizationParameters(
                    users, items, r.ReadDouble(), r.ReadSingleArray(), r.ReadSingleArray(),
                    factorCount, userFactors, itemFactors, seenStarts, seenItems);
            });

        s.Parameters<ImplicitMatrixFactorizationParameters>("hpd.ml.implicit-matrix-factorization-parameters",
            (p, w) => WriteShared(p, w),
            r =>
            {
                var (users, items, factorCount, userFactors, itemFactors, seenStarts, seenItems) = ReadShared(r);
                return new ImplicitMatrixFactorizationParameters(
                    users, items, factorCount, userFactors, itemFactors, seenStarts, seenItems);
            });

        s.Transform<RecommendationScoringTransform>("hpd.ml.recommendation-scoring",
            (t, w) => { w.WriteParameters(t.Parameters); w.Write(t.UserColumn); w.Write(t.ItemColumn); },
            r => new RecommendationScoringTransform(r.ReadParameters<RecommendationParameters>(), r.ReadString(), r.ReadString()));
    }

    private static void WriteShared(RecommendationParameters p, ModelWriter w)
    {
        WriteIds(p.Users, w);
        WriteIds(p.Items, w);
        w.Write(p.FactorCount);
        w.WriteArray(p.UserFactors);
        w.WriteArray(p.ItemFactors);
        w.WriteArray(p.SeenStarts);
        w.WriteArray(p.SeenItems);
    }

    private static (IdList, IdList, int, float[], float[], int[], int[]) ReadShared(ModelReader r)
        => (ReadIds(r), ReadIds(r), r.ReadInt32(), r.ReadSingleArray(), r.ReadSingleArray(), r.ReadInt32Array(), r.ReadInt32Array());

    private static void WriteIds(IdList ids, ModelWriter w)
    {
        w.WriteScalarType(ids.Type);
        w.Write(ids.Count);
        foreach (var id in ids)
            w.WriteScalar(id);
    }

    private static IdList ReadIds(ModelReader r)
    {
        var ids = Array.CreateInstance(r.ReadScalarType(), r.ReadCount(sizeof(short)));
        for (int i = 0; i < ids.Length; i++)
            ids.SetValue(r.ReadScalar(), i);
        return IdList.Of(ids);
    }
}
