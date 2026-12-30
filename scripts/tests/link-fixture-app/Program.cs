// Test fixture for the 47c link RPCs through rendered Compose:
//   serve <port> <expectedAppToken> <allowedCamera> <deniedCamera> <allowedClip> <deniedClip>
//   call  <siteDaprGrpcPort> <daprApiToken> <gatewayAppId> <fsAppId> <allowedCamera>
//         <deniedCamera> <allowedClip> <deniedClip> <seed> <length>
// The server stands in for VmsFs on the Node contour behind the rendered Dapr sidecar; the client
// calls the Site's Dapr sidecar exactly as Site web-vms does through the link gateway.
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vms.Fs;

var mode = args.Length > 0 ? args[0] : "";
if (mode == "serve")
{
  var port = int.Parse(args[1]);
  var expectedToken = args[2];
  var allowedCamera = args[3];
  var deniedCamera = args[4];
  var allowedClip = args[5];
  var deniedClip = args[6];

  var builder = WebApplication.CreateBuilder();
  builder.Logging.ClearProviders();
  builder.Services.AddSingleton(new TokenInterceptor(expectedToken));
  builder.Services.AddGrpc(o => o.Interceptors.Add<TokenInterceptor>());
  builder.Services.AddSingleton(new FixtureState(allowedCamera, deniedCamera, allowedClip, deniedClip));
  builder.Services.AddSingleton<FixtureFs>();
  builder.WebHost.ConfigureKestrel(k =>
    k.ListenLocalhost(port, l => l.Protocols = HttpProtocols.Http2));
  var app = builder.Build();
  app.MapGrpcService<FixtureFs>();
  Console.WriteLine($"FIXTURE_READY port={port}");
  Console.Out.Flush();
  app.Run();
  return 0;
}

if (mode == "call")
{
  var daprPort = int.Parse(args[1]);
  var apiToken = args[2];
  var gatewayAppId = args[3];
  var fsAppId = args[4];
  var allowedCamera = args[5];
  var deniedCamera = args[6];
  var allowedClip = args[7];
  var deniedClip = args[8];
  var seed = int.Parse(args[9]);
  var length = int.Parse(args[10]);

  using var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{daprPort}");
  var client = new FsService.FsServiceClient(channel);

  Metadata Headers(bool stream)
  {
    var headers = new Metadata
    {
      { "dapr-app-id", gatewayAppId },
      { "x-vms-target-app-id", fsAppId },
      { "dapr-api-token", apiToken },
    };
    if (stream) headers.Add("dapr-stream", "true");
    return headers;
  }

  var failures = 0;

  // 1. GetFsActivity: the fixture returns one allowed and one denied camera event; membership
  // scope must filter the denied one out.
  try
  {
    using var call = client.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = 50 },
      new CallOptions(headers: Headers(false), deadline: DateTime.UtcNow.AddSeconds(20)));
    var response = await call.ResponseAsync;
    var cameras = response.Events.Select(e => e.CameraId).ToList();
    var ok = cameras.Count == 1 && cameras[0] == allowedCamera && !cameras.Contains(deniedCamera);
    Console.WriteLine($"GET_FS_ACTIVITY_HTTP events=[{string.Join(",", cameras)}] ok={ok}");
    if (!ok) failures++;
  }
  catch (RpcException ex)
  {
    Console.WriteLine($"GET_FS_ACTIVITY_FAIL {ex.StatusCode} {ex.Status.Detail}");
    failures++;
  }

  // 2. ReadArchiveTs allowed clip: GetRecordingByUid proves ownership, then streamed bytes match.
  try
  {
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = allowedClip, Length = (ulong)length },
      new CallOptions(headers: Headers(true), deadline: DateTime.UtcNow.AddSeconds(20)));
    var data = new List<byte>();
    while (await call.ResponseStream.MoveNext(CancellationToken.None))
      data.AddRange(call.ResponseStream.Current.Data.ToByteArray());
    var expected = Pattern(length, seed);
    var match = data.Count == length && data.SequenceEqual(expected);
    Console.WriteLine($"READ_ARCHIVE_OK bytes={data.Count} match={match}");
    if (!match) failures++;
  }
  catch (RpcException ex)
  {
    Console.WriteLine($"READ_ARCHIVE_FAIL {ex.StatusCode} {ex.Status.Detail}");
    failures++;
  }

  // 3. ReadArchiveTs denied clip: the recording belongs to the denied camera; scope check must
  // refuse before any byte is streamed.
  try
  {
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = deniedClip, Length = (ulong)length },
      new CallOptions(headers: Headers(true), deadline: DateTime.UtcNow.AddSeconds(20)));
    var bytes = 0;
    while (await call.ResponseStream.MoveNext(CancellationToken.None))
      bytes += call.ResponseStream.Current.Data.Length;
    Console.WriteLine($"READ_ARCHIVE_DENIED_UNEXPECTED bytes={bytes}");
    failures++;
  }
  catch (RpcException ex)
  {
    Console.WriteLine($"READ_ARCHIVE_DENIED status={ex.StatusCode} bytes=0 detail={ex.Status.Detail}");
  }

  Console.WriteLine(failures == 0 ? "CALL_OK" : $"CALL_FAILED failures={failures}");
  return failures == 0 ? 0 : 1;
}

Console.Error.WriteLine("usage: serve|call ...");
return 2;

static byte[] Pattern(int length, int seed) =>
  Enumerable.Range(0, length).Select(i => (byte)((i * 31 + seed) % 251)).ToArray();

sealed record FixtureState(
  string AllowedCamera, string DeniedCamera, string AllowedClip, string DeniedClip);

sealed class TokenInterceptor(string expectedToken) : Interceptor
{
  private void Check(ServerCallContext context)
  {
    var token = context.RequestHeaders.FirstOrDefault(e =>
      string.Equals(e.Key, "dapr-api-token", StringComparison.OrdinalIgnoreCase))?.Value;
    if (!string.Equals(token, expectedToken, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Unauthenticated, "dapr-api-token mismatch"));
    var appId = context.RequestHeaders.FirstOrDefault(e =>
      string.Equals(e.Key, "dapr-app-id", StringComparison.OrdinalIgnoreCase));
    if (appId is not null)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "dapr-app-id reached the app"));
    Console.WriteLine("FIXTURE_TOKEN_OK");
  }

  public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
    TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
  {
    Check(context);
    return continuation(request, context);
  }

  public override Task ServerStreamingServerHandler<TRequest, TResponse>(
    TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
    ServerStreamingServerMethod<TRequest, TResponse> continuation)
  {
    Check(context);
    return continuation(request, responseStream, context);
  }
}

sealed class FixtureFs(FixtureState state) : FsService.FsServiceBase
{
  public override Task<GetFsActivityResponse> GetFsActivity(
    GetFsActivityRequest request, ServerCallContext context)
  {
    var response = new GetFsActivityResponse();
    response.Events.Add(new FsFileEvent
    {
      ClipUid = state.AllowedClip,
      CameraId = state.AllowedCamera,
      StreamName = "main",
      FilePath = "allowed/main/001.mp4",
      Retained = true,
      SizeBytes = 4096,
      EventType = "recorded",
    });
    response.Events.Add(new FsFileEvent
    {
      ClipUid = state.DeniedClip,
      CameraId = state.DeniedCamera,
      StreamName = "main",
      FilePath = "denied/main/001.mp4",
      Retained = true,
      SizeBytes = 4096,
      EventType = "recorded",
    });
    Console.WriteLine($"FIXTURE_GET_FS_ACTIVITY limit={request.Limit} events={response.Events.Count}");
    return Task.FromResult(response);
  }

  public override Task<GetRecordingByUidResponse> GetRecordingByUid(
    GetRecordingByUidRequest request, ServerCallContext context)
  {
    var response = new GetRecordingByUidResponse();
    foreach (var uid in request.ClipUids)
    {
      var camera = uid == state.AllowedClip ? state.AllowedCamera : state.DeniedCamera;
      response.Recordings.Add(new Recording
      {
        CameraId = camera,
        ClipUid = uid,
        StreamName = "main",
        FilePath = $"{camera}/main/001.mp4",
        SizeBytes = 8192,
      });
    }
    Console.WriteLine($"FIXTURE_GET_RECORDING_BY_UID uids=[{string.Join(",", request.ClipUids)}]");
    return Task.FromResult(response);
  }

  public override async Task ReadArchiveTs(
    ReadArchiveTsRequest request, IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context)
  {
    var length = request.Length == 0 ? 8192 : (int)request.Length;
    var data = Enumerable.Range(0, length).Select(i => (byte)((i * 31 + 17) % 251)).ToArray();
    Console.WriteLine($"FIXTURE_READ_ARCHIVE_TS clip={request.ClipUid} length={length}");
    for (var offset = 0; offset < data.Length; offset += 4096)
    {
      var size = Math.Min(4096, data.Length - offset);
      await responseStream.WriteAsync(new ReadArchiveTsChunk
      {
        Data = ByteString.CopyFrom(data, offset, size),
      }, context.CancellationToken);
    }
  }

  public override Task<OperationStatus> IngestClip(IngestClipRequest request, ServerCallContext context) =>
    throw new RpcException(new Status(StatusCode.Unimplemented, "not a recording fixture"));
}
