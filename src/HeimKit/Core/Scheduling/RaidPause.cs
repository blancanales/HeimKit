namespace HeimKit.Core.Scheduling;

// Track elapsed host time independently of the native timer, which can freeze in an empty area.
internal sealed class RaidPause
{
    internal object? Event { get; private set; }
    private float _last, _emptySince = float.NaN;
    internal bool Held { get; private set; }

    internal bool Update(object? current, float now, float duration, bool? occupied)
    {
        if (!ReferenceEquals(Event, current) || now < _last || occupied != false)
            _emptySince = float.NaN;
        Event = current;
        _last = now;
        if (current != null && occupied == false && float.IsNaN(_emptySince))
            _emptySince = now;
        Held = current != null && (occupied != false || !(duration > 0) || now - _emptySince < duration);
        return Held;
    }
}
