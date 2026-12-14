using Amazon.S3;
using Amazon.S3.Model;
using System.Net;

namespace WebUtau.ServiceCore;

public sealed class S3ArtifactStore : IDisposable {
    private readonly AmazonS3Client client;
    private readonly string bucket;
    public S3ArtifactStore(ServiceRuntimeOptions options) {
        bucket = options.S3Bucket;
        var config = new AmazonS3Config { ForcePathStyle = options.S3ForcePathStyle, AuthenticationRegion = options.S3Region };
        if (!string.IsNullOrEmpty(options.S3Endpoint)) config.ServiceURL = options.S3Endpoint;
        else config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(options.S3Region);
        client = new AmazonS3Client(options.S3AccessKey, options.S3SecretKey, config);
    }

    public void Dispose() => client.Dispose();
    public Task PingAsync() => client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, MaxKeys = 1 });
    public async Task EnsureBucketAsync() {
        try { await PingAsync(); }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) {
            try { await client.PutBucketAsync(bucket); }
            catch (AmazonS3Exception conflict) when (conflict.StatusCode == HttpStatusCode.Conflict) { await PingAsync(); }
        }
    }

    public async Task PutBytesAsync(string key, byte[] bytes, CancellationToken ct = default) {
        using var data = new MemoryStream(bytes, false);
        await client.PutObjectAsync(new PutObjectRequest {
            BucketName = bucket, Key = key, InputStream = data, UseChunkEncoding = false,
            ContentType = key.EndsWith(".wav") ? "audio/wav" : "audio/midi"
        }, ct);
    }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken ct = default) =>
        (await client.GetObjectAsync(bucket, key, ct)).ResponseStream;

    public async Task<byte[]> GetBytesAsync(string key, CancellationToken ct = default) {
        await using var stream = await OpenReadAsync(key, ct);
        using var data = new MemoryStream();
        await stream.CopyToAsync(data, ct);
        return data.ToArray();
    }

    public async Task DeletePrefixAsync(string prefix) {
        if (string.IsNullOrWhiteSpace(prefix) || !prefix.EndsWith('/')) throw new ArgumentException("需要任务目录前缀");
        while (true) {
            var objects = await client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, Prefix = prefix });
            if (objects.S3Objects.Count == 0) return;
            await client.DeleteObjectsAsync(new DeleteObjectsRequest {
                BucketName = bucket, Objects = objects.S3Objects.Select(o => new KeyVersion { Key = o.Key }).ToList()
            });
            if (!objects.IsTruncated) return;
        }
    }
}
