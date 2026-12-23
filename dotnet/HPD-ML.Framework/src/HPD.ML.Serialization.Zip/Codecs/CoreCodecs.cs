namespace HPD.ML.Serialization.Zip;

using HPD.ML.Abstractions;
using HPD.ML.Core;

internal static class CoreCodecs
{
    public static void Register(ZipSerializer s)
    {
        s.Transform<ComposedTransform>("hpd.ml.composed",
            (t, w) =>
            {
                w.Write(t.Transforms.Count);
                foreach (var step in t.Transforms)
                    w.WriteTransform(step);
            },
            r =>
            {
                var steps = new ITransform[r.ReadCount(sizeof(int))];
                for (int i = 0; i < steps.Length; i++)
                    steps[i] = r.ReadTransform();
                return new ComposedTransform(steps);
            });

        s.Transform<ColumnRenameTransform>("hpd.ml.column-rename",
            (t, w) => w.WriteMap(t.Renames),
            r => new ColumnRenameTransform(r.ReadStringMap()));

        s.Transform<ColumnCopyTransform>("hpd.ml.column-copy",
            (t, w) => { w.Write(t.SourceName); w.Write(t.DestinationName); },
            r => new ColumnCopyTransform(r.ReadString(), r.ReadString()));

        s.Transform<ColumnSelectTransform>("hpd.ml.column-select",
            (t, w) => { w.Write(t.KeepsColumns); w.WriteArray([.. t.Columns]); },
            r => r.ReadBoolean()
                ? ColumnSelectTransform.Keep(r.ReadStringArray())
                : ColumnSelectTransform.Drop(r.ReadStringArray()));

        s.Parameters<PipelineParameters>("hpd.ml.pipeline-parameters",
            (p, w) =>
            {
                w.Write(p.Learners.Count);
                foreach (var learner in p.Learners)
                    w.WriteParameters(learner);
            },
            r =>
            {
                var learners = new ILearnedParameters[r.ReadCount(sizeof(int))];
                for (int i = 0; i < learners.Length; i++)
                    learners[i] = r.ReadParameters<ILearnedParameters>();
                return new PipelineParameters(learners);
            });
    }
}
