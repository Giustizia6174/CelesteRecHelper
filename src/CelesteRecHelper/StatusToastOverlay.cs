using System.Diagnostics;
using CelesteRecHelper.Core.Recording;
using Microsoft.Xna.Framework;
using Monocle;

namespace Celeste.Mod.CelesteRecHelper;

/// <summary>Bottom-left transient notices shown while the full recording HUD is hidden.</summary>
internal sealed class StatusToastOverlay : Entity
{
    private const float Scale = 0.5f;
    private const float LineHeight = 34f;
    private const float MarginLeft = 32f;
    private const float BaselineY = 1080f - 36f;
    private readonly StatusToastQueue queue;
    public bool WasRemoved { get; private set; }

    public StatusToastOverlay(StatusToastQueue queue)
    {
        this.queue = queue;
        // Global keeps it across room transitions and respawns; it must also draw while paused.
        Tag = Tags.HUD | Tags.Global | Tags.PauseUpdate | Tags.TransitionUpdate | Tags.FrozenUpdate;
        Depth = -100000;
    }

    public override void Added(Scene scene)
    {
        WasRemoved = false;
        base.Added(scene);
    }

    public override void Removed(Scene scene)
    {
        WasRemoved = true;
        base.Removed(scene);
    }

    public override void Render()
    {
        if (CelesteRecHelperModule.Settings.ShowRecordingHud) return;
        var toasts = queue.Visible(Stopwatch.GetTimestamp());
        // Newest line sits at the bottom; older lines move up.
        for (var i = 0; i < toasts.Count; i++)
        {
            var toast = toasts[toasts.Count - 1 - i];
            var y = BaselineY - LineHeight * (i + 1);
            var color = toast.Toast.Level switch
            {
                ToastLevel.Error => Calc.HexToColor("ff6b5e"),
                ToastLevel.Warning => Calc.HexToColor("ffc857"),
                ToastLevel.Success => Calc.HexToColor("8be28b"),
                _ => Color.White
            };
            ActiveFont.DrawOutline(Format(toast.Toast), new Vector2(MarginLeft, y), Vector2.Zero, Vector2.One * Scale,
                color * toast.Alpha, 2f, Color.Black * toast.Alpha);
        }
    }

    internal static string Format(ToastEvent toast)
    {
        var text = Dialog.Clean(toast.Key);
        for (var i = 0; i < toast.Args.Length; i++)
        {
            // An argument starting with '@' is itself a dialog key, e.g. a failure reason.
            var arg = toast.Args[i];
            text = text.Replace($"(({i}))", arg.StartsWith('@') ? Dialog.Clean(arg[1..]) : arg);
        }
        return text;
    }
}
