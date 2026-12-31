using System.Diagnostics;
using System.Text.Json;
using CapacityService.Grpc;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.AspNetCore.Mvc;
using RegistrationApi.Dtos;

namespace RegistrationApi.Controllers;

[ApiController]
[Route("courses")]
public class CoursesController : ControllerBase
{
    private readonly Capacity.CapacityClient _capacity;
    public CoursesController(Capacity.CapacityClient capacity) => _capacity = capacity;

    [HttpGet]
    public async Task<ActionResult<IEnumerable<CourseDto>>> GetAll(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var reply = await _capacity.ListCoursesAsync(
            new ListCoursesRequest(),
            deadline: GrpcDefaults.DefaultDeadline(),
            cancellationToken: ct);
        sw.Stop();

        Response.Headers["X-Grpc-Duration-Ms"] = sw.ElapsedMilliseconds.ToString();
        Response.Headers["X-Grpc-Protobuf-Bytes"] = reply.CalculateSize().ToString();
        return Ok(reply.Courses.Select(CourseDto.From));
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<CourseDto>> GetById(int id, CancellationToken ct)
    {
        var reply = await _capacity.GetCourseAsync(
            new GetCourseRequest { CourseId = id },
            deadline: GrpcDefaults.DefaultDeadline(),
            cancellationToken: ct);
        return Ok(CourseDto.From(reply));
    }

    /// <summary>
    /// Cầu nối Server-Sent Events (SSE) đọc từ gRPC Server Streaming (WatchSeatChanges)
    /// để cập nhật số chỗ trống theo thời gian thực trực tiếp lên giao diện Web (Chương 5).
    /// </summary>
    [HttpGet("stream")]
    public async Task StreamSeatChanges([FromQuery] int courseId = 0, CancellationToken ct = default)
    {
        Response.Headers["Content-Type"] = "text/event-stream";
        Response.Headers["Cache-Control"] = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        await Response.WriteAsync("event: connected\ndata: {\"status\":\"listening\"}\n\n", ct);
        await Response.Body.FlushAsync(ct);

        try
        {
            using var call = _capacity.WatchSeatChanges(
                new WatchSeatsRequest { CourseId = courseId },
                cancellationToken: ct);

            await foreach (var update in call.ResponseStream.ReadAllAsync(ct))
            {
                var payload = JsonSerializer.Serialize(new
                {
                    courseId = update.CourseId,
                    capacity = update.Capacity,
                    registered = update.Registered,
                    remaining = update.Remaining,
                    reason = update.Reason,
                    occurredAtUtc = update.OccurredAtUtc
                });

                await Response.WriteAsync($"event: seatChanged\ndata: {payload}\n\n", ct);
                await Response.Body.FlushAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Trình duyệt đóng kết nối SSE
        }
        catch (RpcException ex)
        {
            var errPayload = JsonSerializer.Serialize(new
            {
                grpcStatusCode = ex.StatusCode.ToString(),
                detail = ex.Status.Detail
            });
            if (!ct.IsCancellationRequested)
            {
                await Response.WriteAsync($"event: grpcError\ndata: {errPayload}\n\n", CancellationToken.None);
                await Response.Body.FlushAsync(CancellationToken.None);
            }
        }
    }

    /// <summary>
    /// Endpoint chẩn đoán & kiểm thử trực tiếp các cơ chế gRPC Chương 5 từ giao diện Web:
    /// mode = invalid | notfound | deadline | benchmark
    /// </summary>
    [HttpGet("diagnostics/grpc-test")]
    public async Task<IActionResult> RunGrpcDiagnostic(
        [FromQuery] string mode = "benchmark",
        [FromQuery] int iterations = 20,
        CancellationToken ct = default)
    {
        switch (mode.Trim().ToLowerInvariant())
        {
            case "invalid":
                // Gửi mã lớp <= 0 để CapacityService ném RpcException(InvalidArgument) -> HTTP 400
                await _capacity.GetCourseAsync(
                    new GetCourseRequest { CourseId = -1 },
                    deadline: GrpcDefaults.DefaultDeadline(),
                    cancellationToken: ct);
                return Ok();

            case "notfound":
                // Gửi mã lớp không tồn tại để CapacityService ném RpcException(NotFound) -> HTTP 404
                await _capacity.GetCourseAsync(
                    new GetCourseRequest { CourseId = 99999 },
                    deadline: GrpcDefaults.DefaultDeadline(),
                    cancellationToken: ct);
                return Ok();

            case "deadline":
                // Deadline đã hết hạn (-1ms) giống Listing 5.4 Chương 5 -> RpcException(DeadlineExceeded) -> HTTP 504
                await _capacity.ListCoursesAsync(
                    new ListCoursesRequest(),
                    deadline: DateTime.UtcNow.AddMilliseconds(-1),
                    cancellationToken: ct);
                return Ok();

            case "benchmark":
            {
                var safeIterations = Math.Clamp(iterations, 5, 100);
                var sw = Stopwatch.StartNew();
                ListCoursesReply? lastReply = null;

                for (var i = 0; i < safeIterations; i++)
                {
                    lastReply = await _capacity.ListCoursesAsync(
                        new ListCoursesRequest(),
                        deadline: GrpcDefaults.DefaultDeadline(5),
                        cancellationToken: ct);
                }
                sw.Stop();

                var protobufBytes = lastReply?.CalculateSize() ?? 0;
                var jsonDtos = lastReply?.Courses.Select(CourseDto.From).ToArray() ?? [];
                var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(jsonDtos).Length;

                return Ok(new
                {
                    iterations = safeIterations,
                    totalGrpcMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                    avgGrpcMs = Math.Round(sw.Elapsed.TotalMilliseconds / safeIterations, 2),
                    protobufBytes,
                    jsonBytes,
                    sizeSavingPercent = jsonBytes > 0
                        ? Math.Round((1.0 - (double)protobufBytes / jsonBytes) * 100.0, 1)
                        : 0.0,
                    courseCount = jsonDtos.Length
                });
            }

            default:
                return BadRequest(new ProblemDetails
                {
                    Status = 400,
                    Title = "Chế độ kiểm thử gRPC không hợp lệ",
                    Detail = "Hỗ trợ: invalid, notfound, deadline, benchmark."
                });
        }
    }
}
