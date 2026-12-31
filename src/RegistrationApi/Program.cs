using System.Text.Json.Serialization;
using CapacityService.Grpc;
using Microsoft.EntityFrameworkCore;
using RegistrationApi;
using RegistrationApi.Data;
using RegistrationApi.GraphQL;
using RegistrationApi.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.AddDbContext<RegistrationDbContext>(o =>
    o.UseNpgsql(builder.Configuration.GetConnectionString("RegistrationDb")));

builder.Services.AddGrpcClient<Capacity.CapacityClient>(o =>
    o.Address = new Uri(builder.Configuration["Services:CapacityGrpc"]!));

builder.Services.AddScoped<CourseGraphqlExecutor>();
builder.Services.AddSingleton<IEventPublisher, RabbitMqEventPublisher>();

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GrpcExceptionHandler>();

var app = builder.Build();

app.UseExceptionHandler();

app.UseDefaultFiles();
app.UseStaticFiles();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapControllers();

// Điểm cuối GraphQL (Chương 4: kết hợp REST cho thao tác ghi & GraphQL cho truy vấn tổng hợp)
app.MapGet("/graphql/schema", () => Results.Text(CourseGraphqlExecutor.SchemaSdl, "text/plain; charset=utf-8"));

app.MapPost("/graphql", async (GraphqlRequest request, CourseGraphqlExecutor executor, CancellationToken ct) =>
{
    var response = await executor.ExecuteAsync(request.Query, ct);
    return response.HasErrors
        ? Results.BadRequest(response)
        : Results.Ok(response);
});

// Kiểm tra sức khỏe dịch vụ (Health Check)
app.MapGet("/health", async (RegistrationDbContext db, Capacity.CapacityClient capacity, CancellationToken ct) =>
{
    bool dbOk;
    try
    {
        using var dbCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        dbCts.CancelAfter(TimeSpan.FromSeconds(1.5));
        dbOk = await db.Database.CanConnectAsync(dbCts.Token);
    }
    catch
    {
        dbOk = false;
    }

    bool grpcOk;
    try
    {
        await capacity.ListCoursesAsync(
            new ListCoursesRequest(),
            deadline: GrpcDefaults.DefaultDeadline(2),
            cancellationToken: ct);
        grpcOk = true;
    }
    catch
    {
        grpcOk = false;
    }

    return Results.Ok(new
    {
        service = "RegistrationApi",
        status = dbOk && grpcOk ? "healthy" : "degraded",
        postgres = dbOk ? "up" : "down",
        capacityGrpc = grpcOk ? "up" : "down",
        graphqlEndpoint = "/graphql",
        timestampUtc = DateTime.UtcNow
    });
});

app.Run();
