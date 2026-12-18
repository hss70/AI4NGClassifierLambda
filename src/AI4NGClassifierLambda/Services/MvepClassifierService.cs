using System.Globalization;
using AI4NGClassifierLambda.Interfaces;
using AI4NGClassifierLambda.Models;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace AI4NGClassifierLambda.Services;

/// <summary>Read-only access to completed MVEP classifiers.</summary>
public sealed class MvepClassifierService : IMvepClassifierService
{
    private const long MaxSafeInteger = 9007199254740991L;
    private readonly IAmazonDynamoDB _dynamoDb;
    private readonly string _tableName;

    public MvepClassifierService(IAmazonDynamoDB dynamoDb, IConfiguration configuration)
    {
        _dynamoDb = dynamoDb;
        _tableName = configuration["MVEP_CLASSIFIER_TABLE"]
            ?? throw new InvalidOperationException("MVEP_CLASSIFIER_TABLE is not configured.");
        if (string.IsNullOrWhiteSpace(_tableName))
            throw new InvalidOperationException("MVEP_CLASSIFIER_TABLE is not configured.");
    }

    public async Task<IReadOnlyList<MvepClassifier>> GetAllAsync(
        string userId, CancellationToken cancellationToken = default)
    {
        ValidateUser(userId);
        var request = new QueryRequest
        {
            TableName = _tableName,
            IndexName = "UserIdTimestampIndex",
            KeyConditionExpression = "userId = :user",
            FilterExpression = "artifactStatus = :complete AND paradigm = :mvep",
            ExpressionAttributeValues = FilterValues(userId),
            ScanIndexForward = false
        };

        var classifiers = new List<MvepClassifier>();
        do
        {
            var response = await _dynamoDb.QueryAsync(request, cancellationToken);
            foreach (var item in response.Items)
            {
                if (IsVisible(item, userId))
                    classifiers.Add(Map(item));
            }
            request.ExclusiveStartKey = response.LastEvaluatedKey;
        } while (request.ExclusiveStartKey is { Count: > 0 });

        return classifiers;
    }

    public async Task<MvepClassifier?> GetByIdAsync(
        string userId, long classifierId, CancellationToken cancellationToken = default)
    {
        ValidateUser(userId);
        ValidateId(classifierId, allowZero: false, nameof(classifierId));
        var response = await _dynamoDb.GetItemAsync(new GetItemRequest
        {
            TableName = _tableName,
            Key = new Dictionary<string, AttributeValue>
            {
                ["classifierId"] = Number(classifierId)
            },
            ConsistentRead = true
        }, cancellationToken);

        return response.Item is not null && IsVisible(response.Item, userId)
            ? Map(response.Item)
            : null;
    }

    public async Task<MvepClassifier?> GetBySessionAsync(
        string userId, long sessionId, CancellationToken cancellationToken = default)
    {
        ValidateUser(userId);
        ValidateId(sessionId, allowZero: true, nameof(sessionId));
        var values = FilterValues(userId);
        values[":session"] = Number(sessionId);
        var request = new QueryRequest
        {
            TableName = _tableName,
            IndexName = "SessionIdTimestampIndex",
            KeyConditionExpression = "sessionId = :session",
            FilterExpression = "userId = :user AND artifactStatus = :complete AND paradigm = :mvep",
            ExpressionAttributeValues = values,
            ScanIndexForward = false,
            // DynamoDB applies filters after evaluating the limit. Continue
            // even on empty pages until a visible model is found or exhausted.
            Limit = 1
        };

        do
        {
            var response = await _dynamoDb.QueryAsync(request, cancellationToken);
            foreach (var item in response.Items)
            {
                if (IsVisible(item, userId) && Long(Value(item, "sessionId")) == sessionId)
                    return Map(item);
            }
            request.ExclusiveStartKey = response.LastEvaluatedKey;
        } while (request.ExclusiveStartKey is { Count: > 0 });

        return null;
    }

    private static Dictionary<string, AttributeValue> FilterValues(string userId) => new()
    {
        [":user"] = new() { S = userId },
        [":complete"] = new() { S = "COMPLETE" },
        [":mvep"] = new() { S = "MVEP" }
    };

    private static bool IsVisible(Dictionary<string, AttributeValue> item, string userId) =>
        item.TryGetValue("userId", out var owner) && owner.S == userId &&
        item.TryGetValue("paradigm", out var paradigm) && paradigm.S == "MVEP" &&
        item.TryGetValue("artifactStatus", out var status) && status.S == "COMPLETE";

    private static void ValidateUser(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new UnauthorizedAccessException("An authenticated user is required.");
    }

    private static void ValidateId(long id, bool allowZero, string name)
    {
        if (id < (allowZero ? 0 : 1) || id > MaxSafeInteger)
            throw new ArgumentException("ID is outside the supported numeric range.", name);
    }

    // Do not use permissive MI mapping helpers here: dropping a coefficient or
    // converting it to float can change predictions. Reject malformed records.
    private static MvepClassifier Map(Dictionary<string, AttributeValue> item)
    {
        var version = Int(Value(item, "schemaVersion"));
        if (version != 1)
            throw new InvalidDataException("Unsupported MVEP classifier schema.");

        var p = Object(Value(item, "mvep"));
        var m = Object(Value(item, "metrics"));
        var parameters = new MvepParameters(
            Array(Value(p, "channels"), Int),
            Array(Value(p, "weights"), Double),
            Int(Value(p, "cType")),
            Double(Value(p, "fs")),
            Array(Value(p, "eegColumns"), Int),
            Int(Value(p, "triggerColumn")),
            Int(Value(p, "stimBase")),
            Int(Value(p, "cueBase")),
            Int(Value(p, "labelColumn")),
            p.TryGetValue("targetOrder", out var targetOrder) && !targetOrder.NULL
                ? Array(targetOrder, Int) : null,
            Double(Value(p, "trialGapSeconds")),
            Int(Value(p, "flashesPerStimulus")),
            Int(Value(p, "averagingCount")),
            Int(Value(p, "numBestChannels")),
            Boolean(Value(p, "filterAcrossChannels")),
            Boolean(Value(p, "kaiserOnlyResample")));

        var metrics = new MvepMetrics(
            Double(Value(m, "binaryLooAccuracy")),
            Array(Value(m, "looPerChannel"), Double),
            Int(Value(m, "selections")),
            Array(Value(m, "targetsUsed"), Int));

        if (parameters.Channels.Length == 0 ||
            parameters.Channels.Length != parameters.NumBestChannels ||
            parameters.Weights.Length != 1 + 9 * parameters.Channels.Length ||
            parameters.Fs <= 0 || metrics.Selections <= 0 ||
            metrics.BinaryLooAccuracy is < 0 or > 1 ||
            metrics.LooPerChannel.Any(a => a is < 0 or > 1))
            throw new InvalidDataException("Invalid MVEP model or training metrics.");

        var classifierId = Long(Value(item, "classifierId"));
        var sessionId = Long(Value(item, "sessionId"));
        if (classifierId <= 0 || classifierId > MaxSafeInteger ||
            sessionId < 0 || sessionId > MaxSafeInteger)
            throw new InvalidDataException("Invalid stored MVEP identifiers.");

        return new MvepClassifier(
            classifierId,
            sessionId,
            String(Value(item, "sessionName")),
            Long(Value(item, "timestamp")),
            String(Value(item, "paradigm")),
            version,
            String(Value(item, "algorithmVersion")),
            parameters,
            metrics);
    }

    private static AttributeValue Number(long value) =>
        new() { N = value.ToString(CultureInfo.InvariantCulture) };

    private static AttributeValue Value(Dictionary<string, AttributeValue> map, string key) =>
        map.TryGetValue(key, out var value) ? value
            : throw new InvalidDataException($"MVEP classifier is missing required field '{key}'.");

    private static Dictionary<string, AttributeValue> Object(AttributeValue value) =>
        value.IsMSet && value.M is not null ? value.M
            : throw new InvalidDataException("Expected an MVEP object.");

    private static T[] Array<T>(AttributeValue value, Func<AttributeValue, T> convert) =>
        value.IsLSet && value.L is not null ? value.L.Select(convert).ToArray()
            : throw new InvalidDataException("Expected an MVEP array.");

    private static string String(AttributeValue value) =>
        !string.IsNullOrWhiteSpace(value.S) ? value.S
            : throw new InvalidDataException("Expected an MVEP string.");

    private static int Int(AttributeValue value) =>
        int.TryParse(value.N, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : throw new InvalidDataException("Expected an MVEP integer.");

    private static long Long(AttributeValue value) =>
        long.TryParse(value.N, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : throw new InvalidDataException("Expected an MVEP long integer.");

    private static double Double(AttributeValue value) =>
        double.TryParse(value.N, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
        double.IsFinite(parsed)
            ? parsed : throw new InvalidDataException("Expected a finite MVEP number.");

    private static bool Boolean(AttributeValue value) =>
        value.IsBOOLSet ? value.BOOL : throw new InvalidDataException("Expected an MVEP boolean.");
}
