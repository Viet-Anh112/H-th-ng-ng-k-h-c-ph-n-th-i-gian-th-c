using CapacityService.Data;
using CapacityService.Grpc;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace CapacityService.Services;

public class CapacityGrpcService : Capacity.CapacityBase
{
    private readonly CapacityDbContext _db;
    private readonly SeatChangeBroadcaster _broadcaster;

    public CapacityGrpcService(CapacityDbContext db, SeatChangeBroadcaster broadcaster)
    {
        _db = db;
        _broadcaster = broadcaster;
    }

    private static CourseReply Map(Course c) => new()
    {
        Id = c.Id,
        Code = c.Code,
        Name = c.Name,
        Capacity = c.Capacity,
        Registered = c.Registered,
        Remaining = c.Capacity - c.Registered
    };

    private static void ValidateCourseId(int courseId)
    {
        if (courseId <= 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Mã lớp học phần phải lớn hơn 0."));
    }

    private async Task<Course> GetOrThrow(int id, CancellationToken ct)
    {
        ValidateCourseId(id);
        var c = await _db.Courses.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return c ?? throw new RpcException(new Status(StatusCode.NotFound, "Không tìm thấy lớp học phần"));
    }

    private void NotifyChange(Course c, string reason)
    {
        _broadcaster.Publish(new SeatChangedReply
        {
            CourseId = c.Id,
            Capacity = c.Capacity,
            Registered = c.Registered,
            Remaining = c.Capacity - c.Registered,
            Reason = reason,
            OccurredAtUtc = DateTime.UtcNow.ToString("O")
        });
    }

    public override async Task<CourseReply> GetCourse(GetCourseRequest request, ServerCallContext context)
        => Map(await GetOrThrow(request.CourseId, context.CancellationToken));

    public override async Task<ListCoursesReply> ListCourses(ListCoursesRequest request, ServerCallContext context)
    {
        var list = await _db.Courses.AsNoTracking().OrderBy(x => x.Id).ToListAsync(context.CancellationToken);
        var reply = new ListCoursesReply();
        reply.Courses.AddRange(list.Select(Map));
        return reply;
    }

    public override async Task<CheckReply> CheckAvailability(CheckRequest request, ServerCallContext context)
    {
        var c = await GetOrThrow(request.CourseId, context.CancellationToken);
        var remaining = c.Capacity - c.Registered;
        return new CheckReply { Available = remaining > 0, Remaining = remaining };
    }

    public override async Task<SeatReply> ReserveSeat(SeatRequest request, ServerCallContext context)
    {
        ValidateCourseId(request.CourseId);
        var ct = context.CancellationToken;

        // UPDATE nguyên tử: chỉ tăng khi còn chỗ
        var affected = await _db.Database.ExecuteSqlInterpolatedAsync(
            $@"UPDATE ""Courses""
               SET ""Registered"" = ""Registered"" + 1
               WHERE ""Id"" = {request.CourseId} AND ""Registered"" < ""Capacity""", ct);

        var c = await GetOrThrow(request.CourseId, ct);
        var remaining = c.Capacity - c.Registered;

        if (affected == 1)
            NotifyChange(c, "Reserved");

        return affected == 1
            ? new SeatReply { Success = true,  Message = "OK",            Remaining = remaining }
            : new SeatReply { Success = false, Message = "Lớp đã đủ chỗ", Remaining = remaining };
    }

    public override async Task<SeatReply> ReleaseSeat(SeatRequest request, ServerCallContext context)
    {
        ValidateCourseId(request.CourseId);
        var ct = context.CancellationToken;

        var affected = await _db.Database.ExecuteSqlInterpolatedAsync(
            $@"UPDATE ""Courses""
               SET ""Registered"" = ""Registered"" - 1
               WHERE ""Id"" = {request.CourseId} AND ""Registered"" > 0", ct);

        var c = await GetOrThrow(request.CourseId, ct);
        var remaining = c.Capacity - c.Registered;

        if (affected == 1)
            NotifyChange(c, "Released");

        return new SeatReply
        {
            Success = affected == 1,
            Message = affected == 1 ? "OK" : "Không có chỗ nào để trả",
            Remaining = remaining
        };
    }

    public override async Task<ReleaseSeatsBatchReply> ReleaseSeatsBatch(
        ReleaseSeatsBatchRequest request, ServerCallContext context)
    {
        var ct = context.CancellationToken;
        if (request.CourseIds.Count == 0)
            return new ReleaseSeatsBatchReply { ReleasedCount = 0, Message = "Không có chỗ nào cần trả" };

        var releasedTotal = 0;
        var grouped = request.CourseIds
            .Where(id => id > 0)
            .GroupBy(id => id);

        foreach (var group in grouped)
        {
            ct.ThrowIfCancellationRequested();
            var courseId = group.Key;
            var count = group.Count();

            var affected = await _db.Database.ExecuteSqlInterpolatedAsync(
                $@"UPDATE ""Courses""
                   SET ""Registered"" = GREATEST(0, ""Registered"" - {count})
                   WHERE ""Id"" = {courseId} AND ""Registered"" > 0", ct);

            if (affected > 0)
            {
                releasedTotal += count;
                var updated = await _db.Courses.AsNoTracking().FirstOrDefaultAsync(x => x.Id == courseId, ct);
                if (updated is not null)
                    NotifyChange(updated, "BatchReleased");
            }
        }

        return new ReleaseSeatsBatchReply
        {
            ReleasedCount = releasedTotal,
            Message = $"Đã trả {releasedTotal} chỗ theo lô (Batch RPC)"
        };
    }

    public override async Task WatchSeatChanges(
        WatchSeatsRequest request,
        IServerStreamWriter<SeatChangedReply> responseStream,
        ServerCallContext context)
    {
        if (request.CourseId < 0)
            throw new RpcException(new Status(StatusCode.InvalidArgument, "course_id phải >= 0 (0 = tất cả lớp)."));

        var (subId, reader) = _broadcaster.Subscribe();
        try
        {
            await foreach (var update in reader.ReadAllAsync(context.CancellationToken))
            {
                if (request.CourseId == 0 || update.CourseId == request.CourseId)
                {
                    await responseStream.WriteAsync(update, context.CancellationToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Client hủy stream hoặc hết phiên -> kết thúc sạch sẽ
        }
        finally
        {
            _broadcaster.Unsubscribe(subId);
        }
    }
}
