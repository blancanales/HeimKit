namespace HeimKit.Features.TameControls;
// Versioned method names keep unknown layouts outside gameplay handlers.
internal enum TameMessage
{
    Hello,
    Policy,
    Pet,
    Attack,
    Cancel,
    Assign,
    Recall,
    Renew,
    Accepted,
    Ended,
    Result,
    PetConfirmed,
    DefensePreference
}

internal readonly struct TameControlsWire
{
    internal const string ToHost = "HeimKit_TameControls_Request1";
    internal const string ToClient = "HeimKit_TameControls_Reply1";
    internal readonly TameMessage Kind;
    internal readonly int Number, Value;
    internal readonly double Expires;
    internal readonly ZDOID Actor, Animal, Target;
    internal TameControlsWire(TameMessage kind, int number = 0, ZDOID actor = default, ZDOID animal = default, ZDOID target = default, int value = 0, double expires = 0)
    {
        Kind = kind;
        Number = number;
        Actor = actor;
        Animal = animal;
        Target = target;
        Value = value;
        Expires = expires;
    }

    internal bool CanStart(ZDOID actor, int latest, double now) => (Kind == TameMessage.Pet || Kind == TameMessage.Attack) &&
        Actor == actor && Number > latest && Expires >= now && Expires - now <= 10;
    internal ZPackage Pack()
    {
        var p = new ZPackage();
        p.Write((int)Kind);
        p.Write(Number);
        p.Write(Actor);
        p.Write(Animal);
        p.Write(Target);
        p.Write(Value);
        p.Write(Expires);
        return p;
    }

    internal static bool Read(ZPackage p, out TameControlsWire message)
    {
        message = default;
        if (p == null || p.Size() != 56)
            return false;
        try
        {
            message = new((TameMessage)p.ReadInt(), p.ReadInt(), p.ReadZDOID(), p.ReadZDOID(), p.ReadZDOID(), p.ReadInt(), p.ReadDouble());
            return p.GetPos() == p.Size();
        }
        catch (System.IO.EndOfStreamException)
        {
            return false;
        }
    }
}
