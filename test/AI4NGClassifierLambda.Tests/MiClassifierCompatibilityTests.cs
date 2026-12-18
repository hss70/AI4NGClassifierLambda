using System.Globalization;
using AI4NGClassifierLambda.Models;
using AI4NGClassifierLambda.Services;
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AI4NGClassifierLambda.Tests;

public sealed class MiClassifierCompatibilityTests
{
    private const string Owner = "test-owner";
    private const long ClassifierId = 123456789;
    private const long Timestamp = 1797559568538L;

    [Theory]
    [InlineData("test-owner/session/plot.png", "test-owner/session/plot.png")]
    [InlineData("/test-owner/session/plot.png", "test-owner/session/plot.png")]
    [InlineData("test-owner/session//app/output/plot.png", "test-owner/session/plot.png")]
    [InlineData("/test-owner/session//app/output/plot.json", "test-owner/session/plot.json")]
    [InlineData("test-owner/session/app/output/plot.png", "test-owner/session/app/output/plot.png")]
    public void NormalisesLegacyS3KeysWithoutChangingValidKeys(string input, string expected)
    {
        Assert.Equal(expected, ClassifierService.NormaliseS3Key(input));
    }

    [Fact]
    public async Task PreservesMillisecondPrecisionAndClassifierParameters()
    {
        using var db = new FakeDynamo { Item = MiItem() };
        var service = Service(db);

        var result = Assert.IsType<Classifier>(
            await service.GetClassifierByIdAsync(Owner, ClassifierId));

        Assert.Equal(ClassifierId, result.ClassifierId);
        var expected = DateTimeOffset.FromUnixTimeMilliseconds(Timestamp).DateTime;
        Assert.Equal(expected, result.UploadDate);
        Assert.Equal(expected, result.LastUpdated);
        Assert.Equal(538, result.UploadDate.Millisecond);
        var parameters = Assert.IsType<Parameters>(result.Parameters);
        Assert.Equal(1.25f, parameters.A0);
        Assert.Equal(new[] { 2.5f, -0.5f }, parameters.A1);
        Assert.NotNull(parameters.FullCfJson);
        Assert.Equal(60, Assert.IsType<T1ResultTable>(result.ResultsTable).AllTrials);
    }

    [Fact]
    public async Task ListRetainsOptionalT1ResultsTableAndQueryDiagnostics()
    {
        using var db = new FakeDynamo { Item = MiItem() };
        var result = Assert.Single(await Service(db).GetAllClassifiersAsync(Owner));

        Assert.Equal(60, Assert.IsType<T1ResultTable>(result.ResultsTable).AllTrials);
        Assert.Equal(2, result.ResultsTable!.Classes);
        var query = Assert.IsType<QueryRequest>(db.LastQuery);
        Assert.Equal("UserIdTimestampIndex", query.IndexName);
        Assert.Equal(Owner, query.ExpressionAttributeValues[":userId"].S);
        Assert.Equal(ReturnConsumedCapacity.TOTAL, query.ReturnConsumedCapacity);
        Assert.True(string.IsNullOrEmpty(query.ProjectionExpression) ||
                    query.ProjectionExpression.Contains("resultsTable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClassifierBelongingToAnotherUserIsNotReturned()
    {
        using var db = new FakeDynamo { Item = MiItem() };
        Assert.Null(await Service(db).GetClassifierByIdAsync("different-owner", ClassifierId));
    }

    private static ClassifierService Service(FakeDynamo db) =>
        new(db, new ConfigurationBuilder().Build());

    private static Dictionary<string, AttributeValue> MiItem() => new()
    {
        ["classifierId"] = new AttributeValue { N = ClassifierId.ToString(CultureInfo.InvariantCulture) },
        ["userId"] = new AttributeValue { S = Owner },
        ["sessionId"] = new AttributeValue { N = "4567" },
        ["sessionName"] = new AttributeValue { S = "MI-test-session" },
        ["timestamp"] = new AttributeValue { N = Timestamp.ToString(CultureInfo.InvariantCulture) },
        ["cf"] = new AttributeValue
        {
            M = new Dictionary<string, AttributeValue>
            {
                ["param"] = new AttributeValue
                {
                    M = new Dictionary<string, AttributeValue>
                    {
                        ["a0"] = new AttributeValue { N = "1.25" },
                        ["a1N"] = new AttributeValue
                        {
                            L = new List<AttributeValue>
                            {
                                new() { N = "2.5" },
                                new() { N = "-0.5" }
                            }
                        }
                    }
                }
            }
        },
        ["resultsTable"] = new AttributeValue
        {
            M = new Dictionary<string, AttributeValue>
            {
                ["classes"] = new AttributeValue { N = "2" },
                ["allTrials"] = new AttributeValue { N = "60" }
            }
        }
    };

    private sealed class FakeDynamo() : AmazonDynamoDBClient(
        new BasicAWSCredentials("test-access-key", "test-secret-key"), RegionEndpoint.EUWest2)
    {
        public Dictionary<string, AttributeValue> Item { get; init; } = new();
        public QueryRequest? LastQuery { get; private set; }

        public override Task<GetItemResponse> GetItemAsync(
            GetItemRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GetItemResponse { Item = Item });

        public override Task<QueryResponse> QueryAsync(
            QueryRequest request, CancellationToken cancellationToken = default)
        {
            LastQuery = request;
            return Task.FromResult(new QueryResponse
            {
                Items = new List<Dictionary<string, AttributeValue>> { Item },
                Count = 1,
                ScannedCount = 1
            });
        }
    }
}
