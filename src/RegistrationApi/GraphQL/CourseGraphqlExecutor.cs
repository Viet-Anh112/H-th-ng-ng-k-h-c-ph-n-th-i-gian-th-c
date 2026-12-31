using System.Text.RegularExpressions;
using CapacityService.Grpc;
using Microsoft.EntityFrameworkCore;
using RegistrationApi.Data;

namespace RegistrationApi.GraphQL;

/// <summary>
/// Bộ thực thi GraphQL gọn nhẹ cho cổng đăng ký học phần (Chương 4).
/// Hỗ trợ chọn trường động, gom nhiều tài nguyên trong 1 request (chống under-fetching / over-fetching)
/// và gom batch gRPC + GROUP BY SQL (chống bài toán N+1).
/// </summary>
public sealed class CourseGraphqlExecutor
{
    public const string SchemaSdl = """
        type Query {
          students: [Student!]!
          student(id: String!): Student
          courses: [Course!]!
          registrations(studentId: String, activeOnly: Boolean): [Registration!]!
        }

        type Student {
          id: String!
          fullName: String!
        }

        type Course {
          id: Int!
          code: String!
          name: String!
          capacity: Int!
          registered: Int!
          remaining: Int!
          isOpen: Boolean!
          occupancyRate: Float!
          registrationCount: Int!
        }

        type Registration {
          id: Int!
          studentId: String!
          courseId: Int!
          courseCode: String
          courseName: String
          status: String!
          createdAt: String!
          cancelledAt: String
        }
        """;

    private static readonly string[] SupportedStudentFields =
    [
        "id",
        "fullName"
    ];

    private static readonly string[] SupportedCourseFields =
    [
        "id",
        "code",
        "name",
        "capacity",
        "registered",
        "remaining",
        "isOpen",
        "occupancyRate",
        "registrationCount"
    ];

    private static readonly string[] SupportedRegistrationFields =
    [
        "id",
        "studentId",
        "courseId",
        "courseCode",
        "courseName",
        "status",
        "createdAt",
        "cancelledAt"
    ];

    private static readonly Student[] SampleStudents =
    [
        new() { Id = "DTC245200687", FullName = "Nông Việt Anh" },
        new() { Id = "SV001", FullName = "Nguyễn Văn An" },
        new() { Id = "SV002", FullName = "Trần Thị Bình" },
        new() { Id = "SV003", FullName = "Lê Văn Cường" },
        new() { Id = "SV004", FullName = "Phạm Thị Dung" }
    ];

    private static readonly CourseReply[] SampleCourses =
    [
        new() { Id = 1, Code = "INT3306", Name = "Phát triển ứng dụng Web", Capacity = 60, Registered = 12, Remaining = 48 },
        new() { Id = 2, Code = "CNM232", Name = "Công nghệ mạng LAN", Capacity = 60, Registered = 15, Remaining = 45 },
        new() { Id = 3, Code = "DAD232", Name = "Phát triển ứng dụng phân tán", Capacity = 50, Registered = 50, Remaining = 0 },
        new() { Id = 4, Code = "AMS331", Name = "Phân tích và quản lý yêu cầu", Capacity = 60, Registered = 5, Remaining = 55 }
    ];

    private static readonly Regex RootSelectionRegex = new(
        @"(?<name>students|student|courses|registrations)\s*(?:\(\s*(?<args>[^)]*)\s*\))?\s*\{\s*(?<fields>[A-Za-z0-9_\s]+?)\s*\}",
        RegexOptions.Compiled);

    private static readonly Regex StringArgRegex = new(
        @"(?<key>[A-Za-z_][A-Za-z0-9_]*)\s*:\s*""(?<val>[^""]*)""",
        RegexOptions.Compiled);

    private static readonly Regex BoolArgRegex = new(
        @"(?<key>[A-Za-z_][A-Za-z0-9_]*)\s*:\s*(?<val>true|false)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly RegistrationDbContext _db;
    private readonly Capacity.CapacityClient _capacity;
    private readonly ILogger<CourseGraphqlExecutor> _logger;

    public CourseGraphqlExecutor(
        RegistrationDbContext db,
        Capacity.CapacityClient capacity,
        ILogger<CourseGraphqlExecutor> logger)
    {
        _db = db;
        _capacity = capacity;
        _logger = logger;
    }

    public async Task<GraphqlResponse> ExecuteAsync(string? query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return GraphqlResponse.FromError("Truy vấn GraphQL không được rỗng.");
        }

        var normalized = Regex.Replace(query, @"#[^\r\n]*", " ");
        normalized = Regex.Replace(normalized, @"\s+", " ").Trim();

        var matches = RootSelectionRegex.Matches(normalized);
        if (matches.Count == 0)
        {
            return GraphqlResponse.FromError(
                "Truy vấn cần có dạng: query { courses { id code name remaining } } hoặc kết hợp students / student(id: \"...\") / registrations.");
        }

        // Bước 1: Kiểm tra hợp đồng lược đồ cho toàn bộ trường được yêu cầu trước khi thực thi
        var selections = new List<ParsedSelection>();
        var validationErrors = new List<string>();

        foreach (Match match in matches)
        {
            var rootName = match.Groups["name"].Value;
            var argsText = match.Groups["args"].Value;
            var fields = match.Groups["fields"].Value
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            if (fields.Length == 0)
            {
                validationErrors.Add($"Khối '{rootName}' phải chọn ít nhất 1 trường.");
                continue;
            }

            var supported = rootName switch
            {
                "students" or "student" => SupportedStudentFields,
                "courses" => SupportedCourseFields,
                "registrations" => SupportedRegistrationFields,
                _ => Array.Empty<string>()
            };

            var unsupported = fields.Except(supported, StringComparer.Ordinal).ToArray();
            if (unsupported.Length > 0)
            {
                validationErrors.Add(
                    $"Trường không hỗ trợ trong '{rootName}': {string.Join(", ", unsupported)}.");
                continue;
            }

            selections.Add(new ParsedSelection(rootName, ParseArgs(argsText), fields));
        }

        if (validationErrors.Count > 0)
        {
            return new GraphqlResponse(null, validationErrors.ToArray(), null);
        }

        // Bước 2: Tải dữ liệu theo nhu cầu thực tế & gom batch chống N+1
        var data = new Dictionary<string, object?>();
        var usedOfflineFallback = false;
        var grpcCalls = 0;
        var dbQueries = 0;

        Dictionary<int, CourseReply>? cachedCourseMap = null;
        IReadOnlyList<CourseReply>? cachedCourseList = null;

        async Task<(IReadOnlyList<CourseReply> List, Dictionary<int, CourseReply> Map)> EnsureCoursesLoadedAsync()
        {
            if (cachedCourseList is not null && cachedCourseMap is not null)
                return (cachedCourseList, cachedCourseMap);

            try
            {
                grpcCalls++;
                var reply = await _capacity.ListCoursesAsync(
                    new ListCoursesRequest(),
                    deadline: GrpcDefaults.DefaultDeadline(2),
                    cancellationToken: ct);
                cachedCourseList = reply.Courses.ToArray();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "GraphQL: CapacityService không khả dụng, dùng dữ liệu mẫu học phần.");
                usedOfflineFallback = true;
                cachedCourseList = SampleCourses;
            }

            cachedCourseMap = cachedCourseList.ToDictionary(c => c.Id);
            return (cachedCourseList, cachedCourseMap);
        }

        foreach (var sel in selections)
        {
            switch (sel.RootName)
            {
                case "students":
                {
                    IReadOnlyList<Student> students;
                    try
                    {
                        dbQueries++;
                        students = await _db.Students.AsNoTracking().OrderBy(s => s.Id).ToListAsync(ct);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "GraphQL: Không kết nối được PostgreSQL (students), dùng dữ liệu mẫu.");
                        usedOfflineFallback = true;
                        students = SampleStudents;
                    }

                    data["students"] = students.Select(s => ShapeStudent(s, sel.Fields)).ToArray();
                    break;
                }

                case "student":
                {
                    sel.Args.TryGetValue("id", out var studentId);
                    if (string.IsNullOrWhiteSpace(studentId))
                    {
                        return GraphqlResponse.FromError("Truy vấn 'student' yêu cầu tham số id: \"...\".");
                    }

                    Student? student;
                    try
                    {
                        dbQueries++;
                        student = await _db.Students.AsNoTracking().FirstOrDefaultAsync(s => s.Id == studentId, ct);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "GraphQL: Không kết nối được PostgreSQL (student), dùng dữ liệu mẫu.");
                        usedOfflineFallback = true;
                        student = SampleStudents.FirstOrDefault(s => s.Id == studentId);
                    }

                    data["student"] = student is null ? null : ShapeStudent(student, sel.Fields);
                    break;
                }

                case "courses":
                {
                    var (courses, _) = await EnsureCoursesLoadedAsync();
                    Dictionary<int, int>? activeCountByCourse = null;

                    // Chống N+1: chỉ chạy 1 truy vấn GROUP BY nếu client thực sự chọn trường registrationCount
                    if (sel.Fields.Contains("registrationCount", StringComparer.Ordinal))
                    {
                        try
                        {
                            dbQueries++;
                            activeCountByCourse = await _db.Registrations
                                .AsNoTracking()
                                .Where(r => r.Status == RegistrationStatus.Active)
                                .GroupBy(r => r.CourseId)
                                .Select(g => new { CourseId = g.Key, Count = g.Count() })
                                .ToDictionaryAsync(x => x.CourseId, x => x.Count, ct);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "GraphQL: Không thể đếm registrationCount từ PostgreSQL.");
                            usedOfflineFallback = true;
                            activeCountByCourse = courses.ToDictionary(c => c.Id, c => c.Registered);
                        }
                    }

                    data["courses"] = courses
                        .Select(c => ShapeCourse(c, sel.Fields, activeCountByCourse))
                        .ToArray();
                    break;
                }

                case "registrations":
                {
                    sel.Args.TryGetValue("studentId", out var studentId);
                    var activeOnly = sel.Args.TryGetValue("activeOnly", out var activeText)
                                     && bool.TryParse(activeText, out var parsedBool)
                                     && parsedBool;

                    IReadOnlyList<Registration> regs;
                    try
                    {
                        dbQueries++;
                        var queryable = _db.Registrations.AsNoTracking().AsQueryable();
                        if (!string.IsNullOrWhiteSpace(studentId))
                            queryable = queryable.Where(r => r.StudentId == studentId);
                        if (activeOnly)
                            queryable = queryable.Where(r => r.Status == RegistrationStatus.Active);

                        regs = await queryable.OrderByDescending(r => r.Id).ToListAsync(ct);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "GraphQL: Không kết nối được PostgreSQL (registrations), trả danh sách rỗng.");
                        usedOfflineFallback = true;
                        regs = Array.Empty<Registration>();
                    }

                    // Chống N+1: chỉ gọi gRPC 1 lần duy nhất nếu client thực sự chọn courseCode hoặc courseName
                    Dictionary<int, CourseReply>? courseMap = null;
                    if (sel.Fields.Contains("courseCode", StringComparer.Ordinal) ||
                        sel.Fields.Contains("courseName", StringComparer.Ordinal))
                    {
                        (_, courseMap) = await EnsureCoursesLoadedAsync();
                    }

                    data["registrations"] = regs
                        .Select(r => ShapeRegistration(r, sel.Fields, courseMap))
                        .ToArray();
                    break;
                }
            }
        }

        var extensions = new Dictionary<string, object?>
        {
            ["dataSource"] = usedOfflineFallback ? "offline-sample" : "live-db+grpc",
            ["grpcCalls"] = grpcCalls,
            ["dbQueries"] = dbQueries,
            ["nPlusOneProtected"] = true
        };

        return new GraphqlResponse(data, null, extensions);
    }

    private static Dictionary<string, string> ParseArgs(string argsText)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(argsText)) return dict;

        foreach (Match m in StringArgRegex.Matches(argsText))
            dict[m.Groups["key"].Value] = m.Groups["val"].Value;

        foreach (Match m in BoolArgRegex.Matches(argsText))
            dict[m.Groups["key"].Value] = m.Groups["val"].Value;

        return dict;
    }

    private static Dictionary<string, object?> ShapeStudent(Student s, IReadOnlyList<string> fields)
    {
        var shaped = new Dictionary<string, object?>();
        foreach (var field in fields)
        {
            shaped[field] = field switch
            {
                "id" => s.Id,
                "fullName" => s.FullName,
                _ => null
            };
        }
        return shaped;
    }

    private static Dictionary<string, object?> ShapeCourse(
        CourseReply c,
        IReadOnlyList<string> fields,
        Dictionary<int, int>? activeCountByCourse)
    {
        var shaped = new Dictionary<string, object?>();
        foreach (var field in fields)
        {
            shaped[field] = field switch
            {
                "id" => c.Id,
                "code" => c.Code,
                "name" => c.Name,
                "capacity" => c.Capacity,
                "registered" => c.Registered,
                "remaining" => c.Remaining,
                "isOpen" => c.Remaining > 0,
                "occupancyRate" => c.Capacity > 0 ? Math.Round((double)c.Registered * 100.0 / c.Capacity, 1) : 0.0,
                "registrationCount" => activeCountByCourse is not null && activeCountByCourse.TryGetValue(c.Id, out var cnt)
                    ? cnt
                    : c.Registered,
                _ => null
            };
        }
        return shaped;
    }

    private static Dictionary<string, object?> ShapeRegistration(
        Registration r,
        IReadOnlyList<string> fields,
        Dictionary<int, CourseReply>? courseMap)
    {
        CourseReply? course = null;
        if (courseMap is not null)
            courseMap.TryGetValue(r.CourseId, out course);

        var shaped = new Dictionary<string, object?>();
        foreach (var field in fields)
        {
            shaped[field] = field switch
            {
                "id" => r.Id,
                "studentId" => r.StudentId,
                "courseId" => r.CourseId,
                "courseCode" => course?.Code,
                "courseName" => course?.Name,
                "status" => r.Status.ToString(),
                "createdAt" => r.CreatedAt.ToString("O"),
                "cancelledAt" => r.CancelledAt?.ToString("O"),
                _ => null
            };
        }
        return shaped;
    }

    private sealed record ParsedSelection(
        string RootName,
        Dictionary<string, string> Args,
        string[] Fields);
}

public sealed record GraphqlRequest(string? Query);

public sealed record GraphqlResponse(
    Dictionary<string, object?>? Data,
    string[]? Errors,
    Dictionary<string, object?>? Extensions = null)
{
    public bool HasErrors => Errors is { Length: > 0 };

    public static GraphqlResponse FromError(string message) =>
        new(null, [message], null);
}
