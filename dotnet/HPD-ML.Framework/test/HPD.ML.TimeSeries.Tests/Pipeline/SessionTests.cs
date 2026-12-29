namespace HPD.ML.TimeSeries.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Rows that are given in parts, with the session saved and restored between them, are answered as all at once.</summary>
public class SessionTests
{
    private const int Count = 90;

    private static float[] Series()
        => [.. Enumerable.Range(0, Count).Select(i => i == 70 ? 40f : (float)(Math.Sin(i / 3.0) * 5 + i % 4))];

    private static IDataHandle Rows(float[] values, int from, int count)
        => InMemoryDataHandle.FromColumns(("Value", values.AsSpan(from, count).ToArray()));

    public static TheoryData<string> Detectors => ["iid spike", "iid change", "spectral", "ssa spike", "ssa change", "forecast"];

    private static IModel Fit(string kind)
    {
        var values = Series();
        var data = Rows(values, 0, Count);
        return kind switch
        {
            "iid spike" => Model(new IidSpikeDetector(martingale: MartingaleType.Power, scoreWindowSize: 20)),
            "iid change" => Model(new IidChangePointDetector(scoreWindowSize: 20)),
            "spectral" => Model(new SpectralResidualDetector(windowSize: 16)),
            "ssa spike" => ILearner.SsaSpikeDetection("Value", new() { WindowSize = 10, ScoreWindowSize = 20 }).Fit(data),
            "ssa change" => ILearner.SsaChangePointDetection(
                "Value", new() { WindowSize = 10, ScoreWindowSize = 20, IsChangePoint = true }).Fit(data),
            _ => ILearner.SsaForecasting("Value", new() { WindowSize = 10, Horizon = 3 }).Fit(data)
        };

        IModel Model<TState>(IScanTransform<TState> detector)
            => new Model(new ScanTransformAdapter<TState>(detector), new None(), data.Schema);
    }

    private sealed class None : ILearnedParameters;

    /// <summary>The rows of an answer, without the series, which a session does not give back.</summary>
    private static List<string> Read(IDataHandle answers)
    {
        var names = answers.Schema.Columns.Select(c => c.Name).Where(n => n != "Value").ToList();
        var rows = new List<string>();
        using var cursor = answers.GetCursor(names);
        while (cursor.MoveNext())
            rows.Add(string.Join("|", names.Select(name => cursor.Current.GetValue<object>(name) switch
            {
                float[] many => string.Join(",", many.Select(x => x.ToString("R"))),
                float one => one.ToString("R"),
                var other => other.ToString()
            })));
        return rows;
    }

    [Theory]
    [MemberData(nameof(Detectors))]
    public void RowsInParts_AreAnsweredAsAllAtOnce(string kind)
    {
        var model = Fit(kind);
        var values = Series();
        var all = Read(model.Invoke("predict", Rows(values, 0, Count)));

        var parts = new List<string>();
        byte[]? saved = null;
        foreach (var (from, count) in new[] { (0, 1), (1, 6), (7, 0), (7, 40), (47, 43) })
        {
            var session = model.OpenSession();
            if (saved is not null)
                session.Restore(saved);
            parts.AddRange(Read(session.Push(Rows(values, from, count))));
            saved = session.Save();
            Assert.Equal(from + count, session.Rows);
        }

        Assert.Equal(all, parts);
    }

    [Fact]
    public void AForecast_WaitsForItsWindow_ThenIsThatOfTheWholeHistory()
    {
        var model = Fit("forecast");
        var values = Series();
        var session = model.OpenSession("forecast");
        var settings = new Dictionary<string, object> { ["horizon"] = 5 };

        Assert.Empty(Read(session.Push(Rows(values, 0, 9), settings)));
        var first = Read(session.Push(Rows(values, 9, 1), settings));
        var later = Read(session.Push(Rows(values, 10, Count - 10), settings));

        Assert.Equal(Read(model.Invoke("forecast", Rows(values, 0, 10), settings)), first);
        Assert.Equal(Read(model.Invoke("forecast", Rows(values, 0, Count), settings)), later);
    }

    [Fact]
    public void APushThatFails_ChangesNothing()
    {
        var model = Fit("ssa spike");
        var values = Series();
        var session = model.OpenSession();
        session.Push(Rows(values, 0, 30));
        var before = session.Save();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => session.Push(Rows(values, 30, 5), ct: cancel.Token));
        Assert.Throws<ArgumentException>(() => session.Push(InMemoryDataHandle.FromColumns(("Other", new[] { 1f }))));

        Assert.Equal(before, session.Save());
        Assert.Equal(30, session.Rows);
    }

    [Fact]
    public void WhatIsNoSession_IsRefused()
    {
        var model = Fit("iid spike");
        var session = model.OpenSession();

        Assert.Throws<InvalidOperationException>(() => session.Restore(new byte[] { 1, 2, 3 }));
        var other = Fit("forecast").OpenSession();
        other.Push(Rows(Series(), 0, 20));
        Assert.ThrowsAny<InvalidOperationException>(() =>
        {
            session.Restore(other.Save());
            session.Push(Rows(Series(), 0, 1));
        });
        Assert.Throws<ArgumentException>(() => model.OpenSession("forecast"));
    }
}
