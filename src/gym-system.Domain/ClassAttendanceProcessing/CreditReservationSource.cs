using System.Globalization;

namespace gym_system.Domain.ClassAttendanceProcessing;

public static class CreditReservationSource
{
    public const string GateRequest = "GateRequest";
    public const string ClassWorkItem = "ClassWorkItem";
    public const string ManualPresence = "ManualPresence";

    public static string GateKey(Guid requestId) => requestId.ToString("D");
    public static string NumberKey(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static void Validate(string type, string key)
    {
        if (type is null || key is null || type.Length > 24 || key.Length > 64)
            throw new ArgumentException("Reservation source is missing or too long.");
        if (type == GateRequest)
        {
            if (!Guid.TryParseExact(key, "D", out var request) || request == Guid.Empty
                || GateKey(request) != key)
                throw new ArgumentException("Gate source key must be a canonical request ID.");
            return;
        }
        if (type is ClassWorkItem or ManualPresence
            && long.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number > 0 && NumberKey(number) == key)
            return;
        throw new ArgumentException("Reservation source type or key is invalid.");
    }
}
