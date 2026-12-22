using System.Text.Json;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Expressions;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// Operand typing (048 4.7: a reference's type from its shape against the operator's operand type), the shapes of data and
/// value steps (so later paths are checked), the sort forms and the item-context repair (048 8.3).
/// </summary>
public sealed class ToolGraphOperandAndShapeTests
{
    private const string Open = """{"id":"open","call":"SearchIssues","args":{"query":"x"}}""";
    private const string Build = """{"id":"build","call":"GetBuildStatus","args":{"buildId":"b"}}""";
    private const string Work = """{"id":"work","call":"ListWork"}""";

    private static readonly IReadOnlySet<string> Excluded = ToolGraphPlanChecker.DefaultExcluded;

    private static IReadOnlyList<ToolGraphPlanError> Check(string steps)
    {
        steps = steps.Replace("@open", Open).Replace("@build", Build).Replace("@work", Work);
        using var document = JsonDocument.Parse("{\"steps\":[" + steps + "]}");
        return ToolGraphPlanChecker.Check(document.RootElement.Clone(), ToolGraphTestCatalog.Instance, new ToolGraphSettings { MaxSteps = 20 }, Excluded);
    }

    private static void Reports(string steps, string code, string path)
    {
        var errors = Check(steps);
        Assert.True(errors.Any(e => e.Code == code && e.Path == path),
            $"expected {code} at {path}; got: " + string.Join("; ", errors.Select(static e => $"{e.Code} at {e.Path}: {e.Message}")));
    }

    private static void Clean(string steps)
    {
        var errors = Check(steps);
        Assert.True(errors.Count == 0, string.Join("; ", errors.Select(static e => $"{e.Code} at {e.Path}: {e.Message}")));
    }

    // ---- operand types (C) ----

    [Theory]
    [InlineData("""@open,{"call":"Raw","when":{"gt":["${open.items}",1]}}""", "steps[1].when.gt[0]")]
    [InlineData("""@open,{"call":"Raw","when":{"startsWith":["${open.total}","a"]}}""", "steps[1].when.startsWith[0]")]
    [InlineData("""@open,{"id":"v","value":{"add":["${open.items}",1]}}""", "steps[1].value.add[0]")]
    [InlineData("""@build,{"id":"v","value":{"mul":["${build.status}",2]}}""", "steps[1].value.mul[0]")]
    [InlineData("""@open,{"id":"v","value":{"filter":["${open.items}","${open.total}"]}}""", "steps[1].value.filter[1]")]
    [InlineData("""@open,{"id":"v","value":{"filter":["${open.items}","${item.title}"]}}""", "steps[1].value.filter[1]")]
    [InlineData("""@open,{"id":"v","value":{"filter":["${open.total}",true]}}""", "steps[1].value.filter[0]")]
    public void ReferenceOperands_AreCheckedAgainstTheTypeOfTheirPosition(string steps, string path)
    {
        var error = Check(steps).Single(e => e.Path == path);
        Assert.Equal("type_mismatch", error.Code);
        Assert.Contains("takes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ATypeMismatch_NamesTheReferenceAndBothTypes()
    {
        var error = Check("""@open,{"call":"Raw","when":{"startsWith":["${open.total}","a"]}}""").Single();

        Assert.Equal("type_mismatch", error.Code);
        Assert.Contains("open.total", error.Message, StringComparison.Ordinal);
        Assert.Contains("text", error.Message, StringComparison.Ordinal);
        Assert.Contains("number", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""@build,{"call":"Raw","when":{"equals":["${build.status}","Succeeded"]}}""")]
    [InlineData("""@build,{"call":"Raw","when":{"startsWith":["${build.url}","http"]}}""")]
    [InlineData("""@work,{"id":"v","value":{"gt":["${work.0.due}","2024-01-01T00:00:00Z"]}}""")]
    [InlineData("""@work,{"id":"v","value":{"add":["${work.0.estimate}",1]}}""")]
    [InlineData("""@open,{"id":"v","value":{"filter":["${open.items}",{"contains":["${item.labels}","bug"]}]}}""")]
    [InlineData("""@open,{"id":"v","value":{"sum":["${open.items}",{"length":["${item.title}"]}]}}""")]
    [InlineData("""@open,{"id":"v","value":{"some":["${open.items}",{"equals":["${item.id}","a"]}]}}""")]
    public void MatchingTypes_AndNullableValues_AreAccepted(string steps) => Clean(steps);

    [Fact]
    public void ItemInAListOperator_IsTheElementOfItsListOperand()
    {
        Reports("""@open,{"id":"v","value":{"filter":["${open.items}",{"contains":["${item.nope}","bug"]}]}}""", "invalid_path", "steps[1].value.filter[1].contains[0]");
        Reports("""@open,{"id":"v","value":{"filter":["${open.items}",{"gt":["${item.title}",1]}]}}""", "type_mismatch", "steps[1].value.filter[1].gt");
        Reports("""@open,{"id":"v","value":{"map":["${open.items}",{"add":["${item.title}",1]}]}}""", "type_mismatch", "steps[1].value.map[1].add[0]");
    }

    [Fact]
    public void FieldPositions_TakeFieldNamesRelativeToTheItem()
    {
        Clean("""@open,{"id":"v","value":{"sort":["${open.items}","title"]}}""");
        Reports("""@open,{"id":"v","value":{"sort":["${open.items}","nope"]}}""", "invalid_path", "steps[1].value.sort[1]");
        Reports("""@open,{"id":"v","value":{"pick":["${open.items}",["id","nope"]]}}""", "invalid_path", "steps[1].value.pick[1]");
        Clean("""@open,{"id":"v","value":{"pick":["${open.items}",{"literal":{"who":"id"}}]}}""");
        Reports("""@open,{"id":"v","value":{"pick":["${open.items}",{"literal":{"who":"nope"}}]}}""", "invalid_path", "steps[1].value.pick[1]");
        // get reads a path inside its first operand, not an item
        Clean("""@work,{"id":"v","value":{"get":["${work.0}","owner.name"]}}""");
        Reports("""@work,{"id":"v","value":{"get":["${work.0}","owner.nope"]}}""", "invalid_path", "steps[1].value.get[1]");
    }

    [Fact]
    public void AsNames_AreTheElementTypeOfEach()
    {
        Clean("""@open,{"each":"${open.items}","as":"q","call":"AddComment","args":{"id":"${q.id}","text":"t"},"repeat":{"until":{"startsWith":["${q.title}","a"]},"max":2}}""");
        Reports("""@open,{"each":"${open.items}","as":"q","call":"AddComment","args":{"id":"x","text":"t"},"repeat":{"until":{"gt":["${q.title}",1]},"max":2}}""", "type_mismatch", "steps[1].repeat.until.gt");
    }

    [Fact]
    public void Each_TakesAListWrittenInThePlan_AndChecksWhatReadsItsItems()
    {
        Clean("""{"each":["1","2"],"call":"GetBuildStatus","args":{"buildId":"${item}"}}""");
        Clean("""{"each":[3,17],"as":"n","call":"GetBuildLogs","args":{"buildId":"b","tail":"${n}"}}""");
        Clean("""{"each":[{"id":"a","note":"x"},{"id":"b"}],"call":"AddComment","args":{"id":"${item.id}","text":"t"}}""");
        Clean("""{"each":[],"call":"GetBuildStatus","args":{"buildId":"x"}}""");
        Reports("""{"each":["1"],"call":"GetBuildLogs","args":{"buildId":"b","tail":"${item}"}}""", "type_mismatch", "steps[0].args.tail");
        Reports("""{"each":[{"id":"a"}],"call":"AddComment","args":{"id":"${item.nope}","text":"t"}}""", "invalid_path", "steps[0].args.id");
        Reports("""@open,{"each":["${open.items.0.id}"],"call":"GetBuildStatus","args":{"buildId":"${item}"}}""", "invalid_plan", "steps[1].each");
        Reports("""{"each":{"a":1},"call":"GetBuildStatus","args":{"buildId":"x"}}""", "invalid_plan", "steps[0].each");
    }

    [Fact]
    public void CommaListOptions_AreAcceptedAsAListOfTheirValues()
    {
        Clean("""@build,{"call":"Raw","when":{"matches":["${build.url}","^http",{"options":["ignoreCase","multiline"]}]}}""");
        Reports("""@build,{"call":"Raw","when":{"matches":["${build.url}","^http",{"options":["nope"]}]}}""", "invalid_plan", "steps[1].when.matches[2]");
    }

    [Fact]
    public void AnIssueInABareArray_IsLocatedByTheArraysOwnIndexes()
    {
        Reports("""@build,{"call":"Raw","when":{"in":["${build.status}",["a","${build.nope}"]]}}""", "invalid_path", "steps[1].when.in[1][1]");
        Reports("""@build,{"call":"Raw","when":{"in":["${build.status}",{"list":["a","${build.nope}"]}]}}""", "invalid_path", "steps[1].when.in[1].list[1]");
    }

    [Fact]
    public void Show_OnAList_SelectsFieldsOfEachItem()
    {
        Clean("""@open,{"id":"s","from":"${open.items}","take":2,"show":["id","title"]}""");
        Clean("""@open,{"each":"${open.items}","call":"GetBuildStatus","args":{"buildId":"${item.id}"},"show":["status"]}""");
        Reports("""@open,{"id":"s","from":"${open.items}","take":2,"show":["nope"]}""", "invalid_path", "steps[1].show[0]");
    }

    [Fact]
    public void AStepThatContinuesOnError_IsReadAsItsResultOrAsItsError()
    {
        const string Step = """{"id":"w","call":"AddComment","args":{"id":"1","text":"t"},"onError":"continue"}""";
        Clean(Step + "," + """{"call":"AddComment","args":{"id":"${w.error.code}","text":"${w.error.message}"}}""");
        Clean(Step + "," + """{"call":"AddComment","args":{"id":"${w.id}","text":"t"}}""");
        Reports("""{"id":"w","call":"AddComment","args":{"id":"1","text":"t"}},{"call":"AddComment","args":{"id":"${w.error.code}","text":"t"}}""", "invalid_path", "steps[1].args.id");
    }

    // ---- data and value step shapes (D) ----

    private static string Read(string step, string reference) =>
        "@open,@work," + step + ",{\"call\":\"AddComment\",\"args\":{\"id\":\"x\",\"text\":\"" + reference + "\"}}";

    [Theory]
    [InlineData("""{"id":"s","from":"${open.items}","filter":{"contains":["${item.labels}","bug"]},"distinct":"id","sort":"-title","skip":1,"take":3}""", "${s.0.title}", true)]
    [InlineData("""{"id":"s","from":"${open.items}","take":3}""", "${s.0.nope}", false)]
    [InlineData("""{"id":"s","from":"${open.items}","pick":["id","title"]}""", "${s.0.title}", true)]
    [InlineData("""{"id":"s","from":"${open.items}","pick":["id","title"]}""", "${s.0.labels.0}", false)]
    [InlineData("""{"id":"s","from":"${open.items}","pick":"title"}""", "${s.0}", true)]
    [InlineData("""{"id":"s","from":"${open.items}","pick":"title"}""", "${s.0.x}", false)]
    [InlineData("""{"id":"s","from":"${open.items}","pick":{"x":"id","n":{"length":["${item.title}"]}}}""", "${s.1.x} ${s.0.n}", true)]
    [InlineData("""{"id":"s","from":"${open.items}","pick":{"x":"id"}}""", "${s.0.id}", false)]
    [InlineData("""{"id":"s","from":"${open.items}","pick":{"n":{"length":["${item.title}"]}}}""", "${s.0.n.z}", false)]
    [InlineData("""{"id":"s","from":"${open}"}""", "${s}", false)]
    public void DataStepShapes_FollowTheOperations(string step, string reference, bool valid)
    {
        var errors = Check(Read(step, reference));
        Assert.Equal(valid, errors.Count == 0);
        if (!valid)
            Assert.Contains(errors, static e => e.Code is "invalid_path" or "type_mismatch" or "unknown_shape");
    }

    [Fact]
    public void Pick_KeepsTheNestingOfNestedPaths()
    {
        Clean(Read("""{"id":"s","from":"${work}","pick":["id","owner.name"]}""", "${s.0.owner.name} ${s.0.id}"));
        Reports(Read("""{"id":"s","from":"${work}","pick":["id","owner.name"]}""", "${s.0.owner.email}"), "invalid_path", "steps[3].args.text");
    }

    [Fact]
    public void Pick_AndShow_KeepIndexPathsNested_NotUnderAFlatKey()
    {
        // pick: an index is a key under its list, as the runtime (and Graph's pick) writes it
        Clean(Read("""{"id":"s","from":"${open.items}","pick":["id","labels.0"]}""", "${s.0.labels.0}"));
        Reports(Read("""{"id":"s","from":"${open.items}","pick":["id","labels.0"]}""", "${s.0.title}"), "invalid_path", "steps[3].args.text");
        // show: on a list the paths select fields of each item; paths through an index are checked against the shape
        Clean(Read("""{"id":"s","from":"${open.items}","show":["id","labels.0"]}""", "${s.0.id}"));
        Clean(Read("""{"id":"s","call":"SearchIssues","args":{"query":"q"},"show":["total","items.0.id"]}""", "${s.items.0.id}"));
        Reports(Read("""{"id":"s","call":"SearchIssues","args":{"query":"q"},"show":["items.0.idd"]}""", "x"), "invalid_path", "steps[2].show[0]");
    }

    [Fact]
    public void Flatten_GroupAndAggregates_HaveTheirShapes()
    {
        // flatten: true on a list of lists; flatten: "f" the items of the list at a field
        Clean(Read("""{"id":"s","from":"${open.items}","pick":"labels","flatten":true}""", "${s.0}"));
        Reports(Read("""{"id":"s","from":"${open.items}","pick":"labels","flatten":true}""", "${s.0.x}"), "invalid_path", "steps[3].args.text");
        Clean(Read("""{"id":"s","from":"${open.items}","flatten":"labels"}""", "${s.0}"));
        Reports(Read("""{"id":"s","from":"${open.items}","flatten":"title"}""", "${s.0}"), "type_mismatch", "steps[2].flatten");
        // group is {key, items}: no count field
        Clean(Read("""{"id":"s","from":"${open.items}","group":"title"}""", "${s.0.key} ${s.0.items.0.id}"));
        Reports(Read("""{"id":"s","from":"${open.items}","group":"title"}""", "${s.0.count}"), "invalid_path", "steps[3].args.text");
        // count, sum, avg: numbers; min and max: the field's type
        Clean(Read("""{"id":"s","from":"${open.items}","count":true}""", "n=${s}"));
        Reports(Read("""{"id":"s","from":"${open.items}","count":true}""", "${s.x}"), "invalid_path", "steps[3].args.text");
        Reports(Read("""{"id":"s","from":"${open.items}","sum":{"length":["${item.title}"]}}""", "${s.x}"), "invalid_path", "steps[3].args.text");
        Clean(Read("""{"id":"s","from":"${open.items}","min":"title"}""", "${s}"));
        Reports(Read("""{"id":"s","from":"${open.items}","min":"title"}""", "${s.x}"), "invalid_path", "steps[3].args.text");
        // a later operation reads the item the earlier one left
        Reports(Read("""{"id":"s","from":"${open.items}","pick":["id"],"group":"title"}""", "${s}"), "invalid_path", "steps[2].group");
    }

    [Fact]
    public void Concatenation_KeepsTheItemShapeWhenBothAgree_ElseOnlyTheWholeValue()
    {
        Clean(Read("""{"id":"s","from":["${open.items}","${open.items}"]}""", "${s.0.title}"));
        var ids = """{"id":"ids","from":"${open.items}","pick":"id"},""";
        Reports(Read(ids + """{"id":"s","from":["${open.items}","${ids}"]}""", "${s.0.title}"), "unknown_shape", "steps[4].args.text");
        Clean("@open," + ids + """{"id":"s","from":["${open.items}","${ids}"]},{"call":"CloseAll","args":{"ids":"${s}"}}""");
    }

    [Fact]
    public void ValueStepShapes_FollowTheirExpression()
    {
        Reports(Read("""{"id":"s","value":{"add":[1,2]}}""", "${s.x}"), "invalid_path", "steps[3].args.text");
        Clean(Read("""{"id":"s","value":{"add":[1,2]}}""", "${s}"));
        // a reference keeps the shape it reads
        Clean(Read("""{"id":"s","value":"${open.items}"}""", "${s.0.title}"));
        Reports(Read("""{"id":"s","value":"${open.items}"}""", "${s.0.nope}"), "invalid_path", "steps[3].args.text");
        // a value known only by Any stays whole-value
        Reports(Read("""{"id":"s","value":{"if":[true,1,"a"]}}""", "${s.x}"), "unknown_shape", "steps[3].args.text");
    }

    [Fact]
    public void ChooseHasNoResultOfItsOwn_ButItsBranchStepsAreReadByTheirOwnIds()
    {
        Reports(Read("""{"id":"c","choose":[{"otherwise":true,"steps":[]}]}""", "${c.x}"), "unknown_shape", "steps[3].args.text");
        Clean(Read("""{"choose":[{"when":{"isTrue":[true]},"steps":[{"id":"inner","from":"${open.items}","take":1}]}]}""", "${inner.0.title}"));
    }

    [Fact]
    public void StepsThatReadEachOther_DoNotRecurseForever()
    {
        var errors = Check("""@open,{"id":"a","from":"${b}"},{"id":"b","from":"${a}"}""");

        Assert.Contains(errors, static e => e.Code == "dependency_cycle");
    }

    // ---- sort forms (E) ----

    [Theory]
    [InlineData("""{"id":"s","from":"${open.items}","sort":"title"}""", true)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":"-title"}""", true)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":["-title","id"]}""", true)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":{"desc":"title"}}""", true)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":[{"desc":"title"},"id"]}""", true)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":{"desc":{"length":["${item.title}"]}}}""", true)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":{"length":["${item.title}"]}}""", true)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":"-nope"}""", false)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":{"desc":"nope"}}""", false)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":[{"desc":"title"},"nope"]}""", false)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":{"desc":{"length":["${item.nope}"]}}}""", false)]
    [InlineData("""{"id":"s","from":"${open.items}","sort":5}""", false)]
    public void SortForms_AreCheckedAgainstTheItemShape(string step, bool valid) =>
        Assert.Equal(valid, Check("@open," + step).Count == 0);

    [Fact]
    public void ADescendingFieldThatStartsWithADash_IsWrittenAsDesc()
    {
        // "-x" is the descending shorthand for x; the field "-x" itself is {"desc": ...} of an expression key, so no field named "-x" is read
        var error = Check("""@open,{"id":"s","from":"${open.items}","sort":{"desc":"-title"}}""").Single();

        Assert.Equal(("invalid_path", "steps[1].sort.desc[0]"), (error.Code, error.Path));
    }

    // ---- item-context repair (F) ----

    private static async Task<ToolGraphValidation> Validate(string steps)
    {
        steps = steps.Replace("@open", Open).Replace("@work", Work);
        using var document = JsonDocument.Parse("{\"steps\":[" + steps + "]}");
        return await ToolGraphPlanValidator.ValidateAsync(
            document.RootElement.Clone(), ToolGraphTestCatalog.Instance, new NoActivation(), new ToolGraphSettings(), Excluded, CancellationToken.None);
    }

    private sealed class NoActivation : IToolGraphActivation
    {
        public Task<IReadOnlyList<ActivationOutcome>> ActivateAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ActivationOutcome>>([]);
    }

    [Theory]
    [InlineData("""@work,{"from":"${work}","filter":{"gt":["estimate",5]}}""", "steps[1].filter.gt[0]")]
    [InlineData("""@work,{"from":"${work}","pick":{"n":{"add":["estimate",1]}}}""", "steps[1].pick.n.add[0]")]
    [InlineData("""@work,{"id":"v","value":{"filter":["${work}",{"gt":["estimate",5]}]}}""", "steps[1].value.filter[1].gt[0]")]
    public async Task ABareFieldNameThatIsATypeMismatch_IsCorrectedToTheItemField(string steps, string path)
    {
        var result = await Validate(steps);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.NotNull(error.Corrected);
        Assert.Contains(result.Repairs, repair => repair.Path == path);
        Assert.Contains("${item.", result.Corrected!.Value.GetRawText(), StringComparison.Ordinal);
        Assert.Empty(ToolGraphPlanChecker.Check(result.Corrected.Value, ToolGraphTestCatalog.Instance, new ToolGraphSettings(), Excluded));
    }

    [Theory]
    // text is what the operator takes there and the name is a literal: not a mismatch, never repaired
    [InlineData("""@work,{"from":"${work}","filter":{"equals":["id","id"]}}""")]
    // not a field of the item
    [InlineData("""@work,{"from":"${work}","filter":{"gt":["nope",5]}}""")]
    // outside an item context
    [InlineData("""@work,{"id":"v","value":{"gt":["estimate",5]}}""")]
    public async Task OtherBareNames_AreNotRepaired(string steps)
    {
        var result = await Validate(steps);

        Assert.Null(result.Corrected);
        Assert.DoesNotContain(result.Repairs, static repair => repair.Description.Contains("field name", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheCorrectionIsOfferedOnlyWhenTheCorrectedPlanChecksClean()
    {
        // the bare name is fixable, but another error remains: no corrected plan, the errors of the plan as sent
        var result = await Validate("""@work,{"from":"${work}","filter":{"gt":["estimate",5]}},{"call":"Nope"}""");

        Assert.Null(result.Corrected);
        Assert.Contains(result.Errors, static e => e.Code == "unknown_tool");
    }
}
