using System.Text.Json.Serialization;
using S3Pane.Core.Models;

namespace S3Pane.Infrastructure.Persistence;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = false)]
[JsonSerializable(typeof(TransferJobRequest))]
[JsonSerializable(typeof(List<UploadedPartInfo>))]
[JsonSerializable(typeof(IReadOnlyList<UploadedPartInfo>))]
[JsonSerializable(typeof(TransferSettings))]
[JsonSerializable(typeof(HeaderRulesConfig))]
[JsonSerializable(typeof(SecurityAndEncryptionConfig))]
[JsonSerializable(typeof(ViewerAndSecuritySettings))]
internal sealed partial class S3PanePersistenceJsonContext : JsonSerializerContext;
