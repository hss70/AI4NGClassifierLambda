using System.Text.Json;
using System.Diagnostics;
using System.Globalization;
using AI4NGClassifierLambda.Interfaces;
using AI4NGClassifierLambda.Models;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using AI4NGClassifierLambda.Utils;

namespace AI4NGClassifierLambda.Services
{
    public class ClassifierService : IClassifierService
    {
        private readonly IAmazonDynamoDB _dynamoDb;
        private readonly string _classifierTable;
        private readonly string _fileTable;
        private readonly string _resultsBucket;
        private static readonly string[] TargetGraphs = ["DA plot (smoothed).png", "DA plot.png", "heatmap (Freq v4).png"];
        private static readonly string[] TargetGraphsData = ["DA plot (smoothed).json", "DA plot.json", "heatmap (Freq v4).json"];

        public ClassifierService(IAmazonDynamoDB dynamoDb, IConfiguration configuration)
        {
            _dynamoDb = dynamoDb;
            _classifierTable = Environment.GetEnvironmentVariable("CLASSIFIER_TABLE")!;
            _fileTable = Environment.GetEnvironmentVariable("FILE_TABLE")!;
            _resultsBucket = Environment.GetEnvironmentVariable("RESULTS_BUCKET")!;
        }

        public async Task<List<Classifier>> GetAllClassifiersAsync(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                throw new ArgumentException("UserId is required", nameof(userId));

            var queryRequest = new QueryRequest
            {
                TableName = _classifierTable,
                IndexName = "UserIdTimestampIndex",
                KeyConditionExpression = "userId = :userId",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    { ":userId", new AttributeValue { S = userId } }
                },
                ScanIndexForward = false
            };

            var response = await DynamoDbQuery(queryRequest);

            var classifiers = new List<Classifier>();

            foreach (var item in response.Items)
            {
                Console.WriteLine($"Processing item: {JsonSerializer.Serialize(item)}");
                var classifier = MapToClassifier(item);
                if (classifier != null)
                    classifiers.Add(classifier);
                else
                    Console.WriteLine("Failed to map classifier");
            }

            return classifiers;
        }

        public async Task<Classifier?> GetClassifierByIdAsync(string userId, long classifierId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                throw new ArgumentException("UserId is required", nameof(userId));
            if (classifierId <= 0)
                throw new ArgumentException("ClassifierId must be greater than 0", nameof(classifierId));

            Console.WriteLine($"Looking for classifier with ID: {classifierId} for user: {userId}");

            var getRequest = new GetItemRequest
            {
                TableName = _classifierTable,
                Key = new Dictionary<string, AttributeValue>
                {
                    { "classifierId", new AttributeValue { N = classifierId.ToString() } }
                }
            };

            var sw = Stopwatch.StartNew();
            var response = await _dynamoDb.GetItemAsync(getRequest);
            sw.Stop();
            Console.WriteLine($"GetItem - Table: {_classifierTable}, Key: classifierId={classifierId}, ElapsedMs: {sw.ElapsedMilliseconds}, Status: {response.HttpStatusCode}, RequestId: {response.ResponseMetadata?.RequestId}");

            if (!response.IsItemSet)
            {
                Console.WriteLine($"No classifier found with ID: {classifierId}");
                return null;
            }

            // Verify the userId matches
            if (response.Item.ContainsKey("userId") && response.Item["userId"].S != userId)
            {
                Console.WriteLine($"Classifier {classifierId} belongs to different user");
                return null;
            }

            Console.WriteLine($"Found classifier: {JsonSerializer.Serialize(response.Item)}");
            return MapToClassifier(response.Item);
        }

        public async Task<Classifier?> GetClassifierBySessionIdAsync(string userId, long sessionId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                throw new ArgumentException("UserId is required", nameof(userId));
            if (sessionId <= 0)
                throw new ArgumentException("SessionId must be greater than 0", nameof(sessionId));

            var queryRequest = new QueryRequest
            {
                TableName = _classifierTable,
                IndexName = "SessionIdTimestampIndex",
                KeyConditionExpression = "sessionId = :sessionId",
                FilterExpression = "userId = :userId",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    { ":sessionId", new AttributeValue { N = sessionId.ToString() } },
                    { ":userId", new AttributeValue { S = userId } }
                },
                ScanIndexForward = false,
                Limit = 1
            };

            var response = await DynamoDbQuery(queryRequest);

            if (response.Items.Count == 0)
                return null;

            return MapToClassifier(response.Items[0]);
        }

        public async Task<List<Graph>> GetGraphsForClassifierBySessionAsync(string userId, string sessionId)
        {
            var graphs = new List<Graph>();
            if (string.IsNullOrWhiteSpace(userId))
                throw new ArgumentException("UserId is required", nameof(userId));
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new ArgumentException("SessionId is required", nameof(sessionId));

            // Convert sessionId to long for DynamoDB query
            if (!long.TryParse(sessionId, out var sessionIdLong))
                throw new ArgumentException("SessionId must be a valid number", nameof(sessionId));

            // Query files by sessionId and png extension, filter by userId
            var queryRequest = new QueryRequest
            {
                TableName = _fileTable,
                IndexName = "SessionIdExtensionIndex",
                KeyConditionExpression = "sessionId = :sessionId AND extension = :extension",
                FilterExpression = "userId = :userId",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    { ":sessionId", new AttributeValue { N = sessionIdLong.ToString() } },
                    { ":extension", new AttributeValue { S = "png" } },
                    { ":userId", new AttributeValue { S = userId } }
                }
            };

            var response = await DynamoDbQuery(queryRequest);

            // Filter for target files and fetch from S3
            foreach (var item in response.Items)
            {
                var fileName = item.ContainsKey("fileName") && item["fileName"].S != null ? item["fileName"].S : "";
                var filePath = item.ContainsKey("filePath") && item["filePath"].S != null ? item["filePath"].S : "";

                if (TargetGraphs.Contains(fileName) && !string.IsNullOrEmpty(filePath))
                {
                    try
                    {
                        var fileData = await GetFileFromS3(filePath);
                        graphs.Add(new Graph { Name = fileName, Data = fileData });
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Error fetching file {fileName}: {ex.Message}");
                    }
                }
            }

            return graphs;
        }

        public async Task<List<GraphData>> GetGraphDataForClassifierBySessionAsync(string userId, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                throw new ArgumentException("UserId is required", nameof(userId));
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new ArgumentException("SessionId is required", nameof(sessionId));

            var graphsData = new List<GraphData>();

            // Convert sessionId to long for DynamoDB query
            if (!long.TryParse(sessionId, out var sessionIdLong))
                throw new ArgumentException("SessionId must be a valid number", nameof(sessionId));

            // Query files by sessionId and json extension, filter by userId
            var queryRequest = new QueryRequest
            {
                TableName = _fileTable,
                IndexName = "SessionIdExtensionIndex",
                KeyConditionExpression = "sessionId = :sessionId AND extension = :extension",
                FilterExpression = "userId = :userId",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    { ":sessionId", new AttributeValue { N = sessionIdLong.ToString() } },
                    { ":extension", new AttributeValue { S = "json" } },
                    { ":userId", new AttributeValue { S = userId } }
                }
            };

            var response = await DynamoDbQuery(queryRequest);

            // Filter for target files and fetch from S3
            foreach (var item in response.Items)
            {
                var fileName = item.ContainsKey("fileName") && item["fileName"].S != null ? item["fileName"].S : "";
                var filePath = item.ContainsKey("filePath") && item["filePath"].S != null ? item["filePath"].S : "";

                if (TargetGraphsData.Contains(fileName) && !string.IsNullOrEmpty(filePath))
                {
                    try
                    {
                        var jsonData = await GetJsonFromS3(filePath);
                        graphsData.Add(new GraphData { Name = fileName, Data = jsonData });
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"Error fetching file {fileName}: {ex.Message}");
                    }
                }
            }

            return graphsData;
        }

        private async Task<QueryResponse> DynamoDbQuery(QueryRequest queryRequest)
        {
            var sw = Stopwatch.StartNew();
            queryRequest.ReturnConsumedCapacity = ReturnConsumedCapacity.TOTAL;

            var response = await _dynamoDb.QueryAsync(queryRequest);

            sw.Stop();

            LogDynamoQuery(
                "Query",
                queryRequest.TableName,
                queryRequest.IndexName,
                queryRequest.KeyConditionExpression,
                queryRequest.Limit,
                response.Count,
                response.ScannedCount,
                response.ConsumedCapacity,
                response.LastEvaluatedKey != null && response.LastEvaluatedKey.Count > 0,
                sw.ElapsedMilliseconds,
                response.HttpStatusCode,
                response.ResponseMetadata?.RequestId);

            return response;
        }

        public async Task<List<string>> GetGraphNamesForClassifierBySessionAsync(string userId, string sessionId)
        {
            if (string.IsNullOrWhiteSpace(userId))
                throw new ArgumentException("UserId is required", nameof(userId));
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new ArgumentException("SessionId is required", nameof(sessionId));

            Console.WriteLine($"GetGraphNames - UserId: {userId}, SessionId: {sessionId}");
            var graphNames = new List<string>();

            // Convert sessionId to long for DynamoDB query
            if (!long.TryParse(sessionId, out var sessionIdLong))
                throw new ArgumentException("SessionId must be a valid number", nameof(sessionId));

            Console.WriteLine($"Converted sessionId to long: {sessionIdLong}");

            // Query PNG files by sessionId using SessionIdExtensionIndex
            var queryRequest = new QueryRequest
            {
                TableName = _fileTable,
                IndexName = "SessionIdExtensionIndex",
                KeyConditionExpression = "sessionId = :sessionId AND extension = :extension",
                FilterExpression = "userId = :userId",
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    { ":sessionId", new AttributeValue { N = sessionIdLong.ToString() } },
                    { ":extension", new AttributeValue { S = "png" } },
                    { ":userId", new AttributeValue { S = userId } }
                }
            };

            var response = await DynamoDbQuery(queryRequest);

            // Extract file names
            foreach (var item in response.Items)
            {
                Console.WriteLine($"Processing item: {JsonSerializer.Serialize(item)}");
                var fileName = item.ContainsKey("fileName") && item["fileName"].S != null ? item["fileName"].S : "";

                if (!string.IsNullOrEmpty(fileName))
                {
                    Console.WriteLine($"Adding fileName: {fileName}");
                    var nameWithoutExtension = fileName.EndsWith(".png") ? fileName.Substring(0, fileName.Length - 4) : fileName;
                    graphNames.Add(nameWithoutExtension);
                }
                else
                {
                    Console.WriteLine("fileName is null or empty");
                }
            }

            Console.WriteLine($"Returning {graphNames.Count} graph names: {string.Join(", ", graphNames)}");
            return graphNames.Distinct().ToList();
        }

        public async Task<Graph?> GetGraphByNameForClassifierBySessionAsync(string userId, string sessionId, string graphName)
        {
            Console.WriteLine($"GetGraphByName - UserId: {userId}, SessionId: {sessionId}, GraphName: {graphName}");
            var filePath = await GetGraphFileNameByName(userId, sessionId, graphName, "png");
            if (filePath == null)
            {
                Console.WriteLine($"No file path found for graph: {graphName}");
                return null;
            }

            Console.WriteLine($"Found file path: {filePath}");
            var fileData = await GetFileFromS3(filePath);
            return new Graph { Name = graphName, Data = fileData };
        }

        public async Task<GraphData?> GetGraphDataByNameForClassifierBySessionAsync(string userId, string sessionId, string graphName)
        {
            Console.WriteLine($"GetGraphDataByName - UserId: {userId}, SessionId: {sessionId}, GraphName: {graphName}");
            var filePath = await GetGraphFileNameByName(userId, sessionId, graphName, "json");
            if (filePath == null)
            {
                Console.WriteLine($"No file path found for graph data: {graphName}");
                return null;
            }

            Console.WriteLine($"Found file path: {filePath}");
            var jsonData = await GetJsonFromS3(filePath);
            return new GraphData { Name = graphName, Data = jsonData };
        }

        private async Task<string?> GetGraphFileNameByName(string userId, string sessionId, string graphName, string extension)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(userId))
                    throw new ArgumentException("UserId is required", nameof(userId));
                if (string.IsNullOrWhiteSpace(sessionId))
                    throw new ArgumentException("SessionId is required", nameof(sessionId));
                if (string.IsNullOrWhiteSpace(graphName))
                    throw new ArgumentException("GraphName is required", nameof(graphName));
                if (string.IsNullOrWhiteSpace(extension))
                    throw new ArgumentException("Extension is required", nameof(extension));

                Console.WriteLine($"GetGraphFileNameByName - UserId: {userId}, SessionId: {sessionId}, GraphName: {graphName}, Extension: {extension}");
                var decodedGraphName = Uri.UnescapeDataString(graphName) + $".{extension}";
                Console.WriteLine($"Decoded graph name: {decodedGraphName}");

                if (!long.TryParse(sessionId, out var sessionIdLong))
                {
                    Console.WriteLine($"Failed to parse sessionId: {sessionId}");
                    throw new ArgumentException("SessionId must be a valid number", nameof(sessionId));
                }

                var queryRequest = new QueryRequest
                {
                    TableName = _fileTable,
                    IndexName = "SessionIdFileNameIndex",
                    KeyConditionExpression = "sessionId = :sessionId AND fileName = :fileName",
                    FilterExpression = "userId = :userId",
                    ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    { ":sessionId", new AttributeValue { N = sessionIdLong.ToString() } },
                    { ":fileName", new AttributeValue { S = decodedGraphName } },
                    { ":userId", new AttributeValue { S = userId } }
                },
                    Limit = 1
                };

                var response = await DynamoDbQuery(queryRequest);

                if (response.Items.Count == 0)
                {
                    Console.WriteLine($"No items found for fileName: {decodedGraphName}");
                    return null;
                }

                var item = response.Items[0];
                Console.WriteLine($"Found item: {JsonSerializer.Serialize(item)}");
                var filePath = item.ContainsKey("filePath") && item["filePath"].S != null ? item["filePath"].S : "";

                if (string.IsNullOrEmpty(filePath))
                {
                    Console.WriteLine("FilePath is empty in DynamoDB item");
                    return null;
                }

                Console.WriteLine($"Found filePath: {filePath}");
                return filePath;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error in GetGraphFileNameByName: {ex.Message}");
                Console.WriteLine($"Stack trace: {ex.StackTrace}");
                throw;
            }
        }

        private async Task<string> GetFileFromS3(string filePath)
        {
            var s3Client = new Amazon.S3.AmazonS3Client();

            var request = new Amazon.S3.Model.GetObjectRequest
            {
                BucketName = _resultsBucket,
                Key = NormaliseS3Key(filePath)
            };

            using var response = await s3Client.GetObjectAsync(request);
            using var memoryStream = new MemoryStream();
            await response.ResponseStream.CopyToAsync(memoryStream);
            return Convert.ToBase64String(memoryStream.ToArray());
        }

        private async Task<string> GetJsonFromS3(string filePath)
        {
            var s3Client = new Amazon.S3.AmazonS3Client();

            var request = new Amazon.S3.Model.GetObjectRequest
            {
                BucketName = _resultsBucket,
                Key = NormaliseS3Key(filePath)
            };

            using var response = await s3Client.GetObjectAsync(request);
            using var reader = new StreamReader(response.ResponseStream);
            return await reader.ReadToEndAsync();
        }

        private Classifier? MapToClassifier(Dictionary<string, AttributeValue> item)
        {
            try
            {
                // classifierId
                var classifierIdStr = item.ContainsKey("classifierId") && item["classifierId"].N != null
                    ? item["classifierId"].N
                    : "0";

                // sessionId
                var sessionIdStr = item.ContainsKey("sessionId") && item["sessionId"].N != null
                    ? item["sessionId"].N
                    : "0";

                // sessionName
                var sessionName = item.ContainsKey("sessionName") && item["sessionName"].S != null
                    ? item["sessionName"].S
                    : "Unknown";

                // timestamp
                var timestampStr = item.ContainsKey("timestamp") && item["timestamp"].N != null
                    ? item["timestamp"].N
                    : "0";

                // PeakAccuracy
                var peakAccuracyStr = item.ContainsKey("peakAccuracy") && item["peakAccuracy"].N != null
                    ? item["peakAccuracy"].N
                    : "0.0";
                // ErrorMargin
                var errorMarginStr = item.ContainsKey("errorMargin") && item["errorMargin"].N != null
                    ? item["errorMargin"].N
                    : "0.0";

                if (!long.TryParse(classifierIdStr, out var classifierId))
                    classifierId = 0;

                if (!long.TryParse(sessionIdStr, out var sessionId))
                    sessionId = 0;

                if (!long.TryParse(timestampStr, out var timestamp))
                    timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                // DynamoDB stores Unix epoch milliseconds. Preserve sub-second precision.
                var uploadDate = DateTimeOffset.FromUnixTimeMilliseconds(timestamp).DateTime;

                return new Classifier
                {
                    ClassifierId = classifierId,
                    SessionId = sessionId,
                    SessionName = sessionName,
                    Status = "Ready",
                    UploadDate = uploadDate,
                    LastUpdated = uploadDate,
                    PeakAccuracy = double.TryParse(peakAccuracyStr, out var peakAccuracy) ? peakAccuracy : 0.0,
                    ErrorMargin = double.TryParse(errorMarginStr, out var errorMargin) ? errorMargin : 0.0,
                    Parameters = ExtractParameters(item),
                    ResultsTable = ExtractResultsTable(item)
                };
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error mapping classifier: {ex.Message}");
                return null;
            }
        }

        private Parameters? ExtractParameters(Dictionary<string, AttributeValue> item)
        {
            if (!item.ContainsKey("cf") || item["cf"].M == null)
            {
                Console.WriteLine("No cf field found in item");
                return null;
            }

            try
            {
                var cfMap = item["cf"].M;

                if (!cfMap.ContainsKey("param") || cfMap["param"].M == null)
                    return null;

                var paramMap = cfMap["param"].M;

                // Extract a0 and a1N using helpers
                float a0 = paramMap.GetFloat("a0", 0f);
                var a1Array = paramMap.GetFloatArray("a1N");

                // Convert DynamoDB AttributeValue to clean JSON
                var cleanCfJson = item["cf"].ToPlainObject();

                return new Parameters
                {
                    A0 = a0,
                    A1 = a1Array,
                    FullCfJson = JsonSerializer.Serialize(cleanCfJson)
                };
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error extracting parameters: {ex.Message}");
                return new Parameters
                {
                    A0 = 0f,
                    A1 = Array.Empty<float>(),
                    FullCfJson = null
                };
            }
        }

        private T1ResultTable? ExtractResultsTable(Dictionary<string, AttributeValue> item)
        {
            if (!item.ContainsKey("resultsTable") || item["resultsTable"].M == null)
            {
                Console.WriteLine("No resultsTable field found in item");
                return null;
            }

            try
            {
                var map = item["resultsTable"].M;

                var result = new T1ResultTable
                {
                    SsrCode = map.GetString("ssr_code"),
                    Classes = map.GetInt("classes"),
                    CVfolds = map.GetInt("CVfolds"),
                    AllTrials = map.GetInt("allTrials"),
                    TrPerClass = map.GetIntArray("trPerClass"),
                    TestTrials = map.GetInt("testTrials"),
                    TestTrPerClass = map.GetIntArray("testTrPerClass"),
                    TrainTrials = map.GetInt("trainTrials"),
                    TrainTrPerClass = map.GetIntArray("trainTrPerClass"),
                    CfWinMs = map.GetInt("cfWin_ms"),
                    CfStepMs = map.GetInt("cfStep_ms"),
                    SmoothWidthMs = map.GetInt("smoothWidth_ms"),
                    OptTtId = map.GetInt("opt_tt_ID"),
                    TrigPointMs = map.GetInt("trigPoint_ms"),
                    RefIntervalMs = map.GetIntArray("refInterval_ms"),
                    TaskIntervalMs = map.GetIntArray("taskInterval_ms"),
                    RefPeakMs = map.GetInt("refPeak_ms"),
                    TaskPeakMs = map.GetInt("taskPeak_ms"),
                    SmoothRefPeakMs = map.GetInt("smooth_refPeak_ms"),
                    SmoothTaskPeakMs = map.GetInt("smooth_taskPeak_ms"),
                    RefPeakDA_Mean = map.GetDouble("refPeakDA_mean"),
                    RefPeakDA_Std = map.GetDouble("refPeakDA_std"),
                    TaskPeakDA_Mean = map.GetDouble("taskPeakDA_mean"),
                    TaskPeakDA_Std = map.GetDouble("taskPeakDA_std"),
                    SmoothRefPeakDA_Mean = map.GetDouble("smooth_refPeakDA_mean"),
                    SmoothRefPeakDA_Std = map.GetDouble("smooth_refPeakDA_std"),
                    SmoothTaskPeakDA_Mean = map.GetDouble("smooth_taskPeakDA_mean"),
                    SmoothTaskPeakDA_Std = map.GetDouble("smooth_taskPeakDA_std"),
                    RefPeakDA_Lower_TaskPeakDA_Ttest_P = map.GetDouble("refPeakDA_lower_taskPeakDA_ttest_p"),
                    RefPeakDA_Lower_TaskPeakDA_Wilc_P = map.GetDouble("refPeakDA_lower_taskPeakDA_wilc_p"),
                    SmoothRefPeakDA_Lower_TaskPeakDA_Ttest_P = map.GetDouble("smooth_refPeakDA_lower_taskPeakDA_ttest_p"),
                    SmoothRefPeakDA_Lower_TaskPeakDA_Wilc_P = map.GetDouble("smooth_refPeakDA_lower_taskPeakDA_wilc_p")
                };

                return result;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error extracting results table: {ex.Message}");
                return null;
            }
        }


        private object? ConvertAttributeValueToObject(AttributeValue attributeValue)
        {
            // Delegate to shared extension for consistency
            return attributeValue.ToPlainObject();
        }

        private void LogDynamoQuery(string operation, string table, string? indexName, string keyCondition, int? limit, int count, int scannedCount, ConsumedCapacity? consumedCapacity, bool hasLastEvaluatedKey, long elapsedMs, System.Net.HttpStatusCode statusCode, string? requestId)
        {
            var efficiency = scannedCount > 0 ? Math.Round((double)count / scannedCount * 100, 1) : 100.0;
            var capacityInfo = consumedCapacity != null ? $"RCU: {consumedCapacity.ReadCapacityUnits}" : "N/A";

            Console.WriteLine($"{operation} - Table: {table}, Index: {indexName ?? "N/A"}, KeyCondition: {keyCondition}, Limit: {limit?.ToString() ?? "N/A"}, Count: {count}, ScannedCount: {scannedCount}, Efficiency: {efficiency}%, ConsumedCapacity: {capacityInfo}, Pagination: {hasLastEvaluatedKey}, ElapsedMs: {elapsedMs}, Status: {statusCode}, RequestId: {requestId}");
        }


        // Correct historical output paths before requesting the graph artifact from S3.
        internal static string NormaliseS3Key(string filePath)
        {
            const string erroneousSegment = "//app/output/";

            if (filePath.Contains(erroneousSegment, StringComparison.Ordinal))
            {
                filePath = filePath.Replace(
                    erroneousSegment,
                    "/",
                    StringComparison.Ordinal);
            }

            return filePath.TrimStart('/');
        }
    }
}
