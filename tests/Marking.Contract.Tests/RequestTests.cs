using System.Text;
using Cleanyfin.Marking;

namespace Marking.Contract.Tests;

/// <summary>The household store's request bodies (slice 2) carry values only; authority comes from the login.</summary>
[Trait("Category", "Marking")]
public class RequestTests
{
    private static byte[] B(string json) => Encoding.UTF8.GetBytes(json);

    [Fact]
    public void AnEditCarriesTheRevisionAndExactValuesOnly()
    {
        var edit = MarkingRequests.ParseEdit(B("""{"rev":2,"startMs":5480,"endMs":10520,"category":"violence","severity":2,"action":"skip"}"""));
        Assert.True(edit.Accepted);
        Assert.Equal(2, edit.Value!.Rev);
        Assert.Equal(new MarkEdit(5480, 10520, "violence", null, 2, "skip"), edit.Value.Edit);
    }

    [Theory]
    [InlineData("""{"rev":2,"startMs":1,"endMs":2,"severity":2,"action":"skip","actor":"jf:user:admin"}""", MarkingRefusal.UnknownField)]
    [InlineData("""{"rev":2,"startMs":1,"endMs":2,"severity":2,"action":"skip","state":"accepted"}""", MarkingRefusal.UnknownField)]
    [InlineData("""{"rev":2,"startMs":1,"endMs":2,"severity":2,"action":"skip","rev":3}""", MarkingRefusal.DuplicateKey)]
    [InlineData("""{"rev":2,"startMs":1.0,"endMs":2,"severity":2,"action":"skip"}""", MarkingRefusal.InvalidValue)]
    [InlineData("""{"rev":2,"startMs":1,"endMs":2,"severity":4,"action":"skip"}""", MarkingRefusal.InvalidValue)]
    [InlineData("""{"rev":2,"startMs":1,"endMs":2,"severity":2,"action":"blur"}""", MarkingRefusal.InvalidValue)]
    [InlineData("""{"rev":2,"startMs":1,"endMs":2,"category":"romance","severity":2,"action":"skip"}""", MarkingRefusal.UnknownCategory)]
    [InlineData("""{"startMs":1,"endMs":2,"severity":2,"action":"skip"}""", MarkingRefusal.MissingField)]
    public void AnEditCannotNameAnActorStateOrOutOfRangeValue(string json, MarkingRefusal reason) =>
        Assert.Equal(reason, MarkingRequests.ParseEdit(B(json)).Reason);

    [Fact]
    public void DecisionsDraftsAndPublishAreClosed()
    {
        Assert.Equal(3, MarkingRequests.ParseRevision(B("""{"rev":3}""")).Value!.Rev);
        Assert.Equal(MarkingRefusal.UnknownField, MarkingRequests.ParseRevision(B("""{"rev":3,"actor":"x"}""")).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseRevision(B("""{"rev":0}""")).Reason);
        Assert.Equal(MarkingRefusal.UnknownField, MarkingRequests.ParseRevision(B("""{"rev":3,"replaces":"m:old"}""")).Reason);
        Assert.Equal("m:old", MarkingRequests.ParseAccept(B("""{"rev":3,"replaces":"m:old"}""")).Value!.Replaces);
        Assert.Null(MarkingRequests.ParseAccept(B("""{"rev":3}""")).Value!.Replaces);
        var draft = MarkingRequests.ParseDraft(B("""{"captureRef":"cap:1"}""")).Value!;
        Assert.Equal(("cap:1", (MarkEdit?)null), (draft.CaptureRef, draft.Exact));
        var placed = MarkingRequests.ParseDraft(B("""{"captureRef":"cap:1","exact":{"startMs":1,"endMs":2,"category":"gore","severity":1,"action":"cut"}}""")).Value!;
        Assert.Equal(new MarkEdit(1, 2, "gore", null, 1, "cut"), placed.Exact);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseDraft(B("""{"captureRef":" cap"}""")).Reason);
        Assert.Null(MarkingRequests.ParsePublish(B("{}")).Value!.ExpiresAt);
        Assert.Equal(MarkingRefusal.InvalidTimestamp, MarkingRequests.ParsePublish(B("""{"expiresAt":"tomorrow"}""")).Reason);
        Assert.Equal(MarkingRefusal.UnknownField, MarkingRequests.ParsePublish(B("""{"snapshotRev":"mine"}""")).Reason);
    }

    [Fact]
    public void WhatTheCallerSawIsOptionalAndClosed()
    {
        const string edit = """{"rev":2,"startMs":1,"endMs":2,"category":"gore","severity":2,"action":"skip"%}""";
        Assert.Null(MarkingRequests.ParseEdit(B(edit.Replace("%", ""))).Value!.ExpectedState);
        Assert.Equal("rejected", MarkingRequests.ParseEdit(B(edit.Replace("%", ",\"expectedState\":\"rejected\""))).Value!.ExpectedState);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseEdit(B(edit.Replace("%", ",\"expectedState\":\"gone\""))).Reason);

        Assert.Null(MarkingRequests.ParseDraft(B("""{"captureRef":"cap:1"}""")).Value!.Seen);
        var none = MarkingRequests.ParseDraft(B("""{"captureRef":"cap:1","knownMarks":[]}""")).Value!.Seen!;
        Assert.True(none.BindingRev is null && none.Marks is { Length: 0 });
        var seen = MarkingRequests.ParseDraft(B("""{"captureRef":"cap:1","expectedBindingRev":"bind:1","knownMarks":[{"ref":"mark:1","rev":2,"state":"withdrawn"}]}""")).Value!.Seen!;
        Assert.Equal("bind:1", seen.BindingRev);
        Assert.Equal(new MarkSeen("mark:1", 2, "withdrawn"), Assert.Single(seen.Marks!.Value));
        Assert.Equal(MarkingRefusal.MissingField, MarkingRequests.ParseDraft(B("""{"captureRef":"cap:1","knownMarks":[{"ref":"mark:1","rev":2}]}""")).Reason);
        Assert.Equal(MarkingRefusal.InvalidValue, MarkingRequests.ParseDraft(B("""{"captureRef":"cap:1","knownMarks":"none"}""")).Reason);
    }

    [Fact]
    public void OversizedBodiesAreRefusedBeforeParsing() =>
        Assert.Equal(MarkingRefusal.LimitExceeded, MarkingRequests.ParseRevision(new byte[16 * 1024 + 1]).Reason);
}
