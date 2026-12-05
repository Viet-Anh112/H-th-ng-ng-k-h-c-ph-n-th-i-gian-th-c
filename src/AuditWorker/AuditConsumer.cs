using System.Text.Json;
using Contracts;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace AuditWorker;

public class AuditConsumer : BackgroundService
{
    // PHẢI giống publisher ở Bước 4 (camelCase), nếu không các trường sẽ bị null
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<AuditConsumer> _logger;

    public AuditConsumer(IServiceScopeFactory scopeFactory, IConfiguration config,
        ILogger<AuditConsumer> logger)
    {
        _scopeFactory = scopeFactory;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var section = _config.GetSection("RabbitMq");
        var exchange = section["Exchange"] ?? "registration.events";
        var queue = section["Queue"] ?? "audit.queue";

        var factory = new ConnectionFactory
        {
            HostName = section["Host"] ?? "localhost",
            Port = int.Parse(section["Port"] ?? "5672"),
            UserName = section["User"] ?? "guest",
            Password = section["Password"] ?? "guest",
            AutomaticRecoveryEnabled = true
        };

        IConnection? connection = null;
        while (connection is null && !stoppingToken.IsCancellationRequested)
        {
            try
            {
                connection = factory.CreateConnection("audit-worker");
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Chưa kết nối được RabbitMQ ({Msg}), thử lại sau 5 giây", ex.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
        if (connection is null) return;

        var channel = connection.CreateModel();

        channel.ExchangeDeclare(exchange, ExchangeType.Fanout, durable: true);
        channel.QueueDeclare(queue, durable: true, exclusive: false, autoDelete: false);
        channel.QueueBind(queue, exchange, routingKey: "");
        channel.BasicQos(prefetchSize: 0, prefetchCount: 1, global: false);

        var consumer = new EventingBasicConsumer(channel);
        consumer.Received += (_, ea) => HandleMessage(channel, ea);

        channel.BasicConsume(queue, autoAck: false, consumer);
        _logger.LogInformation("Audit worker đang lắng nghe queue {Queue}", queue);

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }

        channel.Dispose();
        connection.Dispose();
    }

    private void HandleMessage(IModel channel, BasicDeliverEventArgs ea)
    {
        try
        {
            var evt = JsonSerializer.Deserialize<RegistrationEvent>(ea.Body.Span, JsonOptions)
                      ?? throw new InvalidOperationException("Payload rỗng");

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AuditDbContext>();

            db.AuditLogs.Add(new AuditLog
            {
                EventId = evt.EventId,
                EventType = evt.EventType,
                RegistrationId = evt.RegistrationId,
                StudentId = evt.StudentId,
                CourseId = evt.CourseId,
                RemainingSeats = evt.RemainingSeats,
                OccurredAt = evt.OccurredAt
            });
            db.SaveChanges();

            channel.BasicAck(ea.DeliveryTag, multiple: false);
            _logger.LogInformation("Audit: {Type} đăng ký {Id} (SV {Student}, lớp {Course})",
                evt.EventType, evt.RegistrationId, evt.StudentId, evt.CourseId);
        }
        catch (DbUpdateException)
        {
            _logger.LogWarning("Sự kiện đã được ghi trước đó, bỏ qua");
            channel.BasicAck(ea.DeliveryTag, multiple: false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Không xử lý được tin nhắn");
            channel.BasicNack(ea.DeliveryTag, multiple: false, requeue: false);
        }
    }
}
