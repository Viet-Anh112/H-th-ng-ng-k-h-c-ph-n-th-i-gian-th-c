namespace AuditWorker;

public class AuditLog
{
    public int Id { get; set; }
    public Guid EventId { get; set; }
    public string EventType { get; set; } = "";
    public int RegistrationId { get; set; }
    public string StudentId { get; set; } = "";
    public int CourseId { get; set; }
    public int RemainingSeats { get; set; }
    public DateTime OccurredAt { get; set; }
    public DateTime ReceivedAt { get; set; } = DateTime.UtcNow;
}
