#nullable enable

using HPD.Audio.Carriers.Twilio;

namespace HPD.Audio.Carriers;

/// <summary>Adds Twilio to a <see cref="CarrierCallsBuilder"/>.</summary>
public static class TwilioCarrierCallsBuilderExtensions
{
    /// <summary>
    /// Creates a <see cref="TwilioCarrier"/>, adds it, and returns it, so the application can dial
    /// out and end calls through it. The caller disposes the carrier when the application stops.
    /// </summary>
    /// <exception cref="ArgumentException">The options are invalid, or a carrier named <c>twilio</c> was already added.</exception>
    public static TwilioCarrier AddTwilio(this CarrierCallsBuilder builder, TwilioCarrierOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        var carrier = new TwilioCarrier(options);
        try
        {
            builder.Add(carrier);
        }
        catch
        {
            carrier.Dispose();
            throw;
        }

        return carrier;
    }
}
