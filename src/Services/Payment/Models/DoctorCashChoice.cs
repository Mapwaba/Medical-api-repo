namespace LandaDoc.Payment.Models;

// A doctor who switched cash at the clinic off (decided 2026-12-23). No row means the doctor
// takes cash, the default; switching it back on removes the row.
public class DoctorCashChoice
{
    public Guid DoctorId { get; set; }
    public bool AcceptsCash { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
