using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using LandaDoc.Shared.DTOs;

namespace LandaDoc.Payment.Services;

// Reads an appointment from the Appointment service with the caller's own token (there is no
// service-to-service credential; Review does the same). Used when a payment link is made, to check
// the booking and copy its place and time onto the link's public page.
public interface IAppointmentLookup
{
    // null when it doesn't exist or isn't the caller's; throws when Appointment can't answer
    Task<AppointmentDto?> GetAsync(Guid appointmentId, string bearerToken, CancellationToken ct = default);
}

public class AppointmentLookup(HttpClient http) : IAppointmentLookup
{
    // Appointment returns enums as numbers; strings are accepted too
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<AppointmentDto?> GetAsync(Guid appointmentId, string bearerToken, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/appointments/{appointmentId}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        using var resp = await http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return await resp.Content.ReadFromJsonAsync<AppointmentDto>(Json, ct);
        if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden) return null;
        throw new HttpRequestException($"Appointment service answered {(int)resp.StatusCode}", null, resp.StatusCode);
    }
}
