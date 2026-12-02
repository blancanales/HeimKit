using HeimKit.Features.TameControls;

internal static class TameControlsProtocolTests
{
    internal static void Run()
    {
        var actor = new ZDOID(17L, 3u);
        var animal = new ZDOID(18L, 4u);
        var target = new ZDOID(19L, 5u);
        var order = new TameControlsWire(TameMessage.Attack, 42, actor, animal, target, expires: 105);
        var package = order.Pack();
        package.SetPos(0);
        if (!TameControlsWire.Read(package, out var restored) || restored.Kind != TameMessage.Attack || restored.Actor != actor || restored.Animal != animal || restored.Target != target || !restored.CanStart(actor, 41, 100) || restored.CanStart(actor, 42, 100) || restored.CanStart(animal, 41, 100) || restored.CanStart(actor, 41, 106))
            throw new Exception("An attack must belong to the current character, sequence and delivery window.");
        package.Write(false);
        package.SetPos(0);
        if (TameControlsWire.Read(package, out _) || TameControlsWire.Read(new ZPackage(), out _))
            throw new Exception("TameControls accepted an incomplete or extended packet.");
        if (new TameControlsWire(TameMessage.Cancel, 42, actor, expires: 105).CanStart(actor, 41, 100))
            throw new Exception("A recall must never start an attack.");
    }
}
