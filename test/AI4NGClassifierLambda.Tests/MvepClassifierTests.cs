using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using AI4NGClassifierLambda.Controllers;
using AI4NGClassifierLambda.Models;
using AI4NGClassifierLambda.Services;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AI4NGClassifierLambda.Tests;

public class MvepClassifierTests
{
    private const string Owner = "test-owner";
    private const long ClassifierId = 4249662804804308L;
    private const long SessionId = 123456789L;
    private const double PreciseWeight = 12345.678901234567;

    [Fact]
    public async Task MapsFullModelWithoutLosingPrecisionOrLargeIdentifiers()
    {
        using var db = new FakeDynamo { Item = CompletedItem() };
        var classifier = Assert.IsType<MvepClassifier>(
            await Service(db).GetByIdAsync(Owner, ClassifierId));

        Assert.Equal(ClassifierId, classifier.ClassifierId);
        Assert.Equal(SessionId, classifier.SessionId);
        Assert.Equal("test-session", classifier.SessionName);
        Assert.Equal(1797559569000L, classifier.Timestamp);
        Assert.Equal("Ready", classifier.Status);
        Assert.Equal("MVEP", classifier.Paradigm);
        Assert.Equal(1, classifier.SchemaVersion);
        Assert.Equal("attempt4-ld2-v1", classifier.AlgorithmVersion);
        Assert.Equal(new[] { 4, 7, 5 }, classifier.Parameters.Channels);
        Assert.Equal(28, classifier.Parameters.Weights.Length);
        Assert.Equal(PreciseWeight, classifier.Parameters.Weights[1]);
        Assert.Equal(125d, classifier.Parameters.Fs);
        Assert.Equal(new[] { 3, 4, 5, 6, 7 }, classifier.Parameters.EegColumns);
        Assert.Equal(1, classifier.Parameters.CType);
        Assert.Equal(9, classifier.Parameters.TriggerColumn);
        Assert.Equal(10, classifier.Parameters.StimBase);
        Assert.Equal(50, classifier.Parameters.CueBase);
        Assert.Equal(-1, classifier.Parameters.LabelColumn);
        Assert.Equal(1.5, classifier.Parameters.TrialGapSeconds);
        Assert.Equal(5, classifier.Parameters.FlashesPerStimulus);
        Assert.Equal(5, classifier.Parameters.AveragingCount);
        Assert.Equal(3, classifier.Parameters.NumBestChannels);
        Assert.True(classifier.Parameters.FilterAcrossChannels);
        Assert.False(classifier.Parameters.KaiserOnlyResample);
        Assert.Null(classifier.Parameters.TargetOrder);
        Assert.Equal(0.95, classifier.Metrics.BinaryLooAccuracy);
        Assert.Equal(30, classifier.Metrics.Selections);

        Assert.True(db.LastGet!.ConsistentRead);
        Assert.Equal("mvep-test-table", db.LastGet.TableName);
        Assert.Equal(ClassifierId.ToString(CultureInfo.InvariantCulture),
            db.LastGet.Key["classifierId"].N);

        var json = JsonSerializer.SerializeToElement(classifier,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(ClassifierId, json.GetProperty("classifierId").GetInt64());
        Assert.Equal(PreciseWeight, json.GetProperty("parameters").GetProperty("weights")[1].GetDouble());
        Assert.False(json.GetProperty("parameters").GetProperty("kaiserOnlyResample").GetBoolean());
        Assert.Equal(1, json.GetProperty("parameters").GetProperty("cType").GetInt32());
        Assert.Equal(0.95, json.GetProperty("metrics").GetProperty("binaryLooAccuracy").GetDouble());
    }

    [Fact]
    public async Task MapsOptionalTargetOrderWhenPresent()
    {
        var item = CompletedItem();
        item["mvep"].M["targetOrder"] = Integers(5, 4, 3, 2, 1);
        using var db = new FakeDynamo { Item = item };
        var model = await Service(db).GetByIdAsync(Owner, ClassifierId);
        Assert.Equal(new[] { 5, 4, 3, 2, 1 }, model!.Parameters.TargetOrder);
    }

    [Theory]
    [InlineData("userId", "another-user")]
    [InlineData("userId", null)]
    [InlineData("userId", "")]
    [InlineData("artifactStatus", "PENDING")]
    [InlineData("artifactStatus", null)]
    [InlineData("paradigm", "MI")]
    [InlineData("paradigm", null)]
    public async Task GetByIdDoesNotRevealInvisibleModels(string field, string? value)
    {
        var item = CompletedItem();
        if (value is null) item.Remove(field);
        else item[field] = Text(value);
        using var db = new FakeDynamo { Item = item };
        Assert.Null(await Service(db).GetByIdAsync(Owner, ClassifierId));
    }

    [Fact]
    public async Task GetByIdReturnsNullWhenMissing()
    {
        using var db = new FakeDynamo();
        Assert.Null(await Service(db).GetByIdAsync(Owner, ClassifierId));
    }

    [Fact]
    public async Task ListTraversesPagesAndChecksOwnershipAndCompletion()
    {
        var other = CompletedItem();
        other["userId"] = Text("someone-else");
        var pending = CompletedItem();
        pending["artifactStatus"] = Text("PENDING");
        var older = CompletedItem(ClassifierId - 1);
        using var db = new FakeDynamo();
        db.Pages.Enqueue(Page([], continuation: "101"));
        db.Pages.Enqueue(Page([CompletedItem(), other, pending], continuation: "102"));
        db.Pages.Enqueue(Page([older]));

        var result = await Service(db).GetAllAsync(Owner);

        Assert.Equal(new[] { ClassifierId, ClassifierId - 1 },
            result.Select(x => x.ClassifierId).ToArray());
        Assert.Equal(new string?[] { null, "101", "102" }, db.Starts.ToArray());
        Assert.All(db.Indexes, index => Assert.Equal("UserIdTimestampIndex", index));
        Assert.All(db.Filters, filter =>
        {
            Assert.Contains("artifactStatus", filter);
            Assert.Contains("paradigm", filter);
        });
        Assert.All(db.Descending, value => Assert.True(value));
        Assert.All(db.QueryOwners, value => Assert.Equal(Owner, value));
    }

    [Fact]
    public async Task SessionLookupSkipsFilteredPagesAndStopsAtLatestOwnedCompletion()
    {
        var other = CompletedItem(ClassifierId + 2);
        other["userId"] = Text("other");
        var pending = CompletedItem(ClassifierId + 1);
        pending["artifactStatus"] = Text("PENDING");
        using var db = new FakeDynamo();
        db.Pages.Enqueue(Page([], continuation: "201"));
        db.Pages.Enqueue(Page([other], continuation: "202"));
        db.Pages.Enqueue(Page([pending], continuation: "203"));
        db.Pages.Enqueue(Page([CompletedItem()], continuation: "204"));
        db.Pages.Enqueue(Page([CompletedItem(ClassifierId - 1)]));

        var model = await Service(db).GetBySessionAsync(Owner, SessionId);

        Assert.Equal(ClassifierId, model!.ClassifierId);
        Assert.Single(db.Pages);
        Assert.Equal(new string?[] { null, "201", "202", "203" }, db.Starts.ToArray());
        Assert.All(db.Indexes, index => Assert.Equal("SessionIdTimestampIndex", index));
        Assert.All(db.Filters, filter => Assert.Contains("userId = :user", filter));
        Assert.All(db.SessionKeys, key => Assert.Equal(SessionId.ToString(CultureInfo.InvariantCulture), key));
        Assert.All(db.Descending, value => Assert.True(value));
    }

    [Fact]
    public async Task SessionLookupReturnsNullAfterExhaustingEmptyPages()
    {
        using var db = new FakeDynamo();
        db.Pages.Enqueue(Page([], continuation: "301"));
        db.Pages.Enqueue(Page([]));
        Assert.Null(await Service(db).GetBySessionAsync(Owner, SessionId));
        Assert.Equal(2, db.Starts.Count);
    }

    [Fact]
    public async Task ZeroIsAValidSessionId()
    {
        var item = CompletedItem();
        item["sessionId"] = Number(0);
        using var db = new FakeDynamo();
        db.Pages.Enqueue(Page([item]));
        Assert.Equal(0L, (await Service(db).GetBySessionAsync(Owner, 0))!.SessionId);
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(9007199254740992L)]
    public async Task InvalidClassifierIdsAreRejectedBeforeQuery(long id)
    {
        using var db = new FakeDynamo();
        await Assert.ThrowsAsync<ArgumentException>(() => Service(db).GetByIdAsync(Owner, id));
        Assert.Null(db.LastGet);
    }

    [Fact]
    public async Task InvalidWeightsCannotBeSilentlyDroppedOrNarrowed()
    {
        var item = CompletedItem();
        item["mvep"].M["weights"].L[1] = Text("not-a-number");
        using var db = new FakeDynamo { Item = item };
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(db).GetByIdAsync(Owner, ClassifierId));
    }

    [Fact]
    public async Task UnsupportedSchemaDoesNotReturnCoefficients()
    {
        var item = CompletedItem();
        item["schemaVersion"] = Number(2);
        using var db = new FakeDynamo { Item = item };
        await Assert.ThrowsAsync<InvalidDataException>(() => Service(db).GetByIdAsync(Owner, ClassifierId));
    }

    [Fact]
    public async Task ControllerRejectsMissingIdentityWithoutAccessingDatabase()
    {
        using var db = new FakeDynamo { Item = CompletedItem() };
        var controller = Controller(db);
        Assert.IsType<UnauthorizedResult>(await controller.GetById(ClassifierId, default));
        Assert.Null(db.LastGet);
    }

    [Theory]
    [InlineData("cognito:username")]
    [InlineData("username")]
    [InlineData("sub")]
    public async Task ControllerUsesExistingCognitoClaimConvention(string claim)
    {
        using var db = new FakeDynamo { Item = CompletedItem() };
        var result = await Controller(db, new Claim(claim, Owner)).GetById(ClassifierId, default);
        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(ClassifierId, Assert.IsType<MvepClassifier>(ok.Value).ClassifierId);
    }

    [Fact]
    public async Task ControllerUsesUsernameBeforeSubAndHidesOtherUsers()
    {
        using var db = new FakeDynamo { Item = CompletedItem() };
        var controller = Controller(db, new Claim("cognito:username", "other"), new Claim("sub", Owner));
        Assert.IsType<NotFoundResult>(await controller.GetById(ClassifierId, default));
    }

    [Fact]
    public async Task ControllerReturnsBadRequestForInvalidIdAndNotFoundForPendingModel()
    {
        var item = CompletedItem();
        item["artifactStatus"] = Text("PENDING");
        using var db = new FakeDynamo { Item = item };
        var controller = Controller(db, new Claim("username", Owner));
        Assert.IsType<BadRequestObjectResult>(await controller.GetById(0, default));
        Assert.IsType<NotFoundResult>(await controller.GetById(ClassifierId, default));
    }

    private static MvepClassifierService Service(FakeDynamo db) =>
        new(db, new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["MVEP_CLASSIFIER_TABLE"] = "mvep-test-table" }).Build());

    private static MvepClassifiersController Controller(FakeDynamo db, params Claim[] claims) =>
        new(Service(db), NullLogger<MvepClassifiersController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
                }
            }
        };

    // Synthetic attributes only. No EEG recordings or participant data.
    private static Dictionary<string, AttributeValue> CompletedItem(long id = ClassifierId) => new()
    {
        ["classifierId"] = Number(id),
        ["sessionId"] = Number(SessionId),
        ["userId"] = Text(Owner),
        ["sessionName"] = Text("test-session"),
        ["timestamp"] = Number(1797559569000L),
        ["paradigm"] = Text("MVEP"),
        ["schemaVersion"] = Number(1),
        ["algorithmVersion"] = Text("attempt4-ld2-v1"),
        ["artifactStatus"] = Text("COMPLETE"),
        ["mvep"] = new AttributeValue
        {
            M = new Dictionary<string, AttributeValue>
            {
                ["channels"] = Integers(4, 7, 5),
                ["weights"] = Doubles(Enumerable.Range(0, 28)
                    .Select(i => i == 1 ? PreciseWeight : i * 0.01d).ToArray()),
                ["cType"] = Number(1), ["fs"] = Number(125),
                ["eegColumns"] = Integers(3, 4, 5, 6, 7),
                ["triggerColumn"] = Number(9), ["stimBase"] = Number(10),
                ["cueBase"] = Number(50), ["labelColumn"] = Number(-1),
                ["trialGapSeconds"] = Number(1.5), ["flashesPerStimulus"] = Number(5),
                ["averagingCount"] = Number(5), ["numBestChannels"] = Number(3),
                ["filterAcrossChannels"] = new() { BOOL = true },
                ["kaiserOnlyResample"] = new() { BOOL = false }
            }
        },
        ["metrics"] = new AttributeValue
        {
            M = new Dictionary<string, AttributeValue>
            {
                ["binaryLooAccuracy"] = Number(0.95),
                ["looPerChannel"] = Doubles(0.90, 0.81, 0.82, 0.91, 0.69),
                ["selections"] = Number(30),
                ["targetsUsed"] = Integers(Enumerable.Range(0, 30).Select(i => i % 5 + 1).ToArray())
            }
        }
    };

    private static AttributeValue Number(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };
    private static AttributeValue Number(double value) => new() { N = value.ToString("R", CultureInfo.InvariantCulture) };
    private static AttributeValue Text(string value) => new() { S = value };
    private static AttributeValue Integers(params int[] values) =>
        new() { L = values.Select(i => Number((long)i)).ToList() };
    private static AttributeValue Doubles(params double[] values) =>
        new() { L = values.Select(Number).ToList() };

    private static QueryResponse Page(List<Dictionary<string, AttributeValue>> items, string? continuation = null) =>
        new()
        {
            Items = items,
            LastEvaluatedKey = continuation is null ? new() : new()
            {
                ["classifierId"] = new AttributeValue { N = continuation }
            }
        };

    // All database calls are intercepted; even credentials are synthetic.
    private sealed class FakeDynamo() : AmazonDynamoDBClient(
        new BasicAWSCredentials("test-access-key", "test-secret-key"), RegionEndpoint.EUWest2)
    {
        public Dictionary<string, AttributeValue> Item { get; init; } = new();
        public GetItemRequest? LastGet { get; private set; }
        public Queue<QueryResponse> Pages { get; } = new();
        public List<string?> Starts { get; } = new();
        public List<string> Indexes { get; } = new();
        public List<string> Filters { get; } = new();
        public List<string> QueryOwners { get; } = new();
        public List<string?> SessionKeys { get; } = new();
        public List<bool> Descending { get; } = new();

        public override Task<GetItemResponse> GetItemAsync(
            GetItemRequest request, CancellationToken cancellationToken = default)
        {
            LastGet = request;
            return Task.FromResult(new GetItemResponse { Item = Item });
        }

        public override Task<QueryResponse> QueryAsync(
            QueryRequest request, CancellationToken cancellationToken = default)
        {
            Starts.Add(request.ExclusiveStartKey is { Count: > 0 }
                ? request.ExclusiveStartKey["classifierId"].N : null);
            Indexes.Add(request.IndexName);
            Filters.Add(request.FilterExpression);
            QueryOwners.Add(request.ExpressionAttributeValues[":user"].S);
            SessionKeys.Add(request.ExpressionAttributeValues.TryGetValue(":session", out var session) ? session.N : null);
            Descending.Add(!request.ScanIndexForward);
            return Task.FromResult(Pages.Dequeue());
        }
    }
}
