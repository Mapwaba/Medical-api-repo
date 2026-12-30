using LandaDoc.Shared.DTOs;

namespace LandaDoc.Appointment.Services;

public enum CreateAppointmentResultStatus
{
    Success,
    SlotConflict,
    Forbidden,
    SlotInPast
}

public record CreateAppointmentResult(CreateAppointmentResultStatus Status, Models.Appointment? Appointment = null);

public enum CompleteAppointmentResultStatus
{
    Success,
    NotFound,
    Forbidden,
    InvalidStatus
}

public record CompleteAppointmentResult(CompleteAppointmentResultStatus Status, Models.Appointment? Appointment = null);

public enum NoShowResultStatus
{
    Success,
    NotFound,
    Forbidden,
    InvalidStatus,   // not a confirmed (paid) appointment
    TooEarly         // the start time hasn't come yet
}

public record NoShowResult(NoShowResultStatus Status, Models.Appointment? Appointment = null);

public enum RescheduleAppointmentResultStatus
{
    Success,
    NotFound,
    Forbidden,
    InvalidStatus,
    SlotConflict,
    SlotInPast
}

public record RescheduleAppointmentResult(RescheduleAppointmentResultStatus Status, Models.Appointment? Appointment = null);

public enum CancelAppointmentResultStatus
{
    Success,
    NotFound,
    Forbidden,
    InvalidStatus,   // already cancelled or completed
    TooLate          // the patient can't cancel once the visit has started
}

public record CancelAppointmentResult(CancelAppointmentResultStatus Status, Models.Appointment? Appointment = null);

public interface IAppointmentService
{
    Task<CancellationPreviewDto?> PreviewCancellationAsync(Guid appointmentId, Guid callerId, bool asDoctor);
    Task<CancelAppointmentResult> CancelAsync(Guid appointmentId, Guid callerId, bool asDoctor, string? reason);
    Task<CreateAppointmentResult> CreateAsync(Guid callerId, CreateAppointmentRequest req);
    Task<Models.Appointment?> GetByIdAsync(Guid id);
    Task<List<Models.Appointment>> GetMineAsync(Guid callerId, string role);
    Task<List<Models.Appointment>> GetAllAsync(DateTime? from, DateTime? to);
    Task<CompleteAppointmentResult> CompleteAsync(Guid appointmentId, Guid doctorId);
    // clinics: the assistant's establishments (null = all, for the doctor)
    Task<NoShowResult> MarkNoShowAsync(Guid appointmentId, Guid doctorId, IReadOnlyList<Guid>? clinics);
    Task<RescheduleAppointmentResult> RescheduleAsync(Guid appointmentId, Guid patientId, RescheduleRequest req);
    Task<AppointmentStatsDto> GetStatsByDoctorAsync();
}
