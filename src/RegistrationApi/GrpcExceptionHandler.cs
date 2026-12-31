using Grpc.Core;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace RegistrationApi;

public static class GrpcDefaults
{
    public static DateTime DefaultDeadline(int seconds = 3) => DateTime.UtcNow.AddSeconds(seconds);
}

public class GrpcExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext ctx, Exception ex, CancellationToken ct)
    {
        if (ex is not RpcException rpc) return false;

        var (status, title) = rpc.StatusCode switch
        {
            StatusCode.InvalidArgument => (400, "Tham số gửi sang CapacityService không hợp lệ"),
            StatusCode.NotFound => (404, "Không tìm thấy dữ liệu học phần"),
            StatusCode.Cancelled => (499, "Yêu cầu gRPC đã bị hủy"),
            StatusCode.DeadlineExceeded => (504, "CapacityService phản hồi quá thời gian chờ (DeadlineExceeded)"),
            StatusCode.Unavailable => (503, "Course Capacity Service không khả dụng"),
            _ => (502, "Lỗi khi gọi Course Capacity Service")
        };

        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = rpc.Status.Detail
        };
        problem.Extensions["grpcStatusCode"] = rpc.StatusCode.ToString();

        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(problem, ct);
        return true;
    }
}
