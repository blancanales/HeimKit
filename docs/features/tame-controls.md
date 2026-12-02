# TameControls

Pet an adult tame once to have it follow you. Pet the same animal again to have it stay. Give the ordinary pet animation time to finish between presses. You can pet boars, hens and unridden lox, asksvin and moose this way. A confirmed pet order shows the animal’s name and its follow or stay message in the center of your screen. Wolves use Valheim's own pet command. Aim at the animal's body to pet it and at the saddle to ride.

Aim at a visible hostile creature within 50 metres of you and press **Y**. Up to eight following wolves, lox, asksvin and moose within 20 metres of you can take the order. **Press Y again to cancel**, even while looking away. Your animals keep their follow assignment and resume ordinary behavior when the order ends. A stay command, portal transfer, lost path or change of simulation owner can end an animal's order early.

Without an order, a following asksvin can keep a hostile creature it detects within 50 metres of you when you enable **Directed attack** in your HeimKit client, the host permits it, and HeimKit runs on the animal’s simulation owner. It still has to see or hear an enemy to acquire it normally. A hit on you does not assign your attacker to the asksvin. Tames treat human players as friendly. The automatic follow limits for a wolf (20 metres), lox and moose (6 metres) remain native.

## Settings

In **F7 → Client Settings → TameControls**, choose **Attack key**, then press a letter, number or function key. **Clear** disables the shortcut. If the key already has an action, the menu identifies it. To use T, first move Valheim's emote wheel to another key. Pet follow toggle and Directed attack can be switched off separately. Personal preferences persist in `heimkit.client.cfg`.

The world host controls **Enabled**, **Pet follow toggle** and **Directed attack** in Server Settings. All default on. Host and client debug switches default off. The owner's client can process an authorized order for another player's followers independently of its own shortcut preference.

## Multiplayer

Install HeimKit on your game client to use the controls. With HeimKit on the host, ordinary pet orders can reach the animal's current owner through Valheim. Directed combat requires HeimKit on the process simulating each fighter. The game reports how many nearby followers accepted an order. On a client-only connection, commands are limited to animals your client already simulates. Vanilla guests retain Valheim's interactions.

TameTravel is optional. When enabled, confirmed pet follow and stay commands also feed its portal consent rules. See [TameTravel](tame-travel.md), the [technical specification](../specs/tame-controls.md) and [multiplayer limitations](../limitations.md#tamecontrols).
