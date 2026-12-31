using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CapacityService.Grpc;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using RegistrationApi.Data;
using RegistrationApi.Dtos;

namespace RegistrationApi.Controllers;

[ApiController]
[Route("students")]
public class StudentsController : ControllerBase
{
    private readonly RegistrationDbContext _db;
    private readonly Capacity.CapacityClient _capacity;

    public StudentsController(RegistrationDbContext db, Capacity.CapacityClient capacity)
    {
        _db = db;
        _capacity = capacity;
    }

    /// <summary>
    /// Minh họa lợi thế HTTP Caching của REST (Chương 4): gắn Cache-Control và ETag (hỗ trợ 304 Not Modified).
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<IEnumerable<StudentDto>>> GetAll(CancellationToken ct)
    {
        var students = await _db.Students.AsNoTracking().OrderBy(s => s.Id).ToListAsync(ct);
        var dtos = students.Select(StudentDto.From).ToArray();

        var json = JsonSerializer.Serialize(dtos);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16];
        var etag = $"\"{hash}\"";

        Response.Headers.CacheControl = "public, max-age=60";
        Response.Headers.ETag = etag;

        if (Request.Headers.IfNoneMatch.ToString() == etag)
            return StatusCode(StatusCodes.Status304NotModified);

        return Ok(dtos);
    }

    [HttpGet("{studentId}/registrations")]
    public async Task<ActionResult<IEnumerable<RegistrationDto>>> GetRegistrations(
        string studentId, CancellationToken ct)
    {
        if (!await _db.Students.AnyAsync(s => s.Id == studentId, ct))
            return NotFound(new ProblemDetails { Title = "Không tìm thấy sinh viên", Status = 404 });

        var regs = await _db.Registrations.AsNoTracking()
            .Where(r => r.StudentId == studentId)
            .OrderByDescending(r => r.CreatedAt)
            .ToListAsync(ct);

        // Lấy thông tin lớp (mã, tên) từ CapacityService bằng 1 lần gọi gRPC có deadline
        var courses = (await _capacity.ListCoursesAsync(
                new ListCoursesRequest(),
                deadline: GrpcDefaults.DefaultDeadline(),
                cancellationToken: ct))
            .Courses.ToDictionary(c => c.Id);

        return Ok(regs.Select(r =>
            RegistrationDto.From(r, courses.TryGetValue(r.CourseId, out var c) ? c : null)));
    }
}
