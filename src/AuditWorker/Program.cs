using AuditWorker;
using Microsoft.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddDbContext<AuditDbContext>(options =>
    options.UseSqlite(builder.Configuration.GetConnectionString("Audit")));

builder.Services.AddHostedService<AuditConsumer>();

var host = builder.Build();

// Tạo file audit.db và bảng nếu chưa có
using (var scope = host.Services.CreateScope())
{
    scope.ServiceProvider.GetRequiredService<AuditDbContext>().Database.EnsureCreated();
}

host.Run();
