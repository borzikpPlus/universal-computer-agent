using Uca.Core;
using static Uca.Core.InputMsg;

namespace Uca.Core.Tests;

/// <summary>
/// Random sessions of physical input, injected input, shields, expiries, Esc and replays, against a model of what the
/// system sees (live events plus replays). Whatever happens, once the user lets go of everything nothing stays down,
/// held input comes back in the order it was typed, and outside the user's window nothing but releases is replayed.
/// </summary>
public class ShieldFuzzTests
{
    static readonly uint[] Vks = [0x41, 0x42, 0x0D, 0x10, 0x11, 0xA2, 0xA3, 0x12, 0xA4, 0x1B];
    static readonly (uint Down, uint Up)[] Buttons = [(LButtonDown, LButtonUp), (RButtonDown, RButtonUp), (MButtonDown, MButtonUp)];

    /// <param name="foreign">UCA_SHIELD_FOREIGN: unmarked injected input is then the user's, held and replayed like physical.</param>
    sealed class Session(Random rnd, bool foreign)
    {
        public readonly ShieldRig R = new(foreign);
        readonly bool[] _phys = new bool[256], _sys = new bool[256], _physBtn = new bool[3], _sysBtn = new bool[3];
        readonly List<RawInput> _holds = [];
        int _dropped;
        bool _active;

        static bool IsAlt(uint vk) => vk is 0x12 or 0xA4 or 0xA5;

        void SeeKey(RawInput e) { if (e.Keyboard) _sys[e.Vk & 0xFF] = e.Msg is KeyDown or SysKeyDown; }

        void See(RawInput e)
        {
            if (e.Keyboard) { SeeKey(e); return; }
            for (int b = 0; b < 3; b++)
            {
                if (e.Msg == Buttons[b].Down) _sysBtn[b] = true;
                else if (e.Msg == Buttons[b].Up) _sysBtn[b] = false;
            }
        }

        void Apply(RawInput e, ShieldDecision d)
        {
            switch (d)
            {
                case ShieldDecision.Pass or ShieldDecision.Live or ShieldDecision.Abort: See(e); break;
                case ShieldDecision.Hold: _holds.Add(e); break;
                case ShieldDecision.Swallow when e.Msg != MouseMove && !(e.Keyboard && e.Vk == 0x1B): _dropped++; break; // Esc: never held, so never dropped
            }
            // A swallowed Esc press stays swallowed until its release, after its shield too.
            Assert.True(_active || d == ShieldDecision.Pass || (d == ShieldDecision.Swallow && e.Keyboard && e.Vk == 0x1B), $"{d} without a shield");
        }

        void Key(uint vk, bool down, InputOrigin o = InputOrigin.Physical)
        {
            _phys[vk] = down;
            uint msg = IsAlt(vk) || (vk == 0x1B && (_phys[0x12] || _phys[0xA4])) ? (down ? SysKeyDown : SysKeyUp) : (down ? KeyDown : KeyUp);
            var e = new RawInput(true, msg, vk, vk + 0x100, 0, 0, 0, 0);
            Apply(e, R.S.OnKey(o, msg, vk, vk + 0x100, 0));
        }

        void Button(int b, bool down, InputOrigin o = InputOrigin.Physical)
        {
            _physBtn[b] = down;
            uint msg = down ? Buttons[b].Down : Buttons[b].Up;
            int x = rnd.Next(-1000, 3000), y = rnd.Next(0, 2000);
            Apply(new RawInput(false, msg, 0, 0, 0, x, y, 0), R.S.OnMouse(o, msg, x, y, 0));
        }

        void Other()
        {
            uint msg = rnd.Next(2) == 0 ? MouseMove : MouseWheel;
            Apply(new RawInput(false, msg, 0, 0, 0, 1, 2, 120u << 16), R.S.OnMouse(InputOrigin.Physical, msg, 1, 2, 120u << 16));
        }

        void Injected()
        {
            var o = rnd.Next(2) == 0 ? InputOrigin.UcaMarked : InputOrigin.ForeignInjected;
            if (o == InputOrigin.ForeignInjected && foreign)
            {
                // An on-screen keyboard's keys, a remote tool's clicks: the user's, mixed in with their physical input.
                if (rnd.Next(2) == 0) { var vk = Vks[rnd.Next(Vks.Length)]; Key(vk, !_phys[vk], o); }
                else { var b = rnd.Next(3); Button(b, !_physBtn[b], o); }
                return;
            }
            var d = rnd.Next(2) == 0
                ? R.S.OnKey(o, rnd.Next(2) == 0 ? KeyDown : KeyUp, Vks[rnd.Next(Vks.Length)], 0, 0)
                : R.S.OnMouse(o, Buttons[rnd.Next(3)].Down, 0, 0, 0);
            Assert.Equal(ShieldDecision.Pass, d);
        }

        void Flood()
        {
            // A spinning wheel or a held-down key autorepeating: enough to overflow the buffer.
            if (!_active) return;
            var downs = Vks.Where(v => _phys[v] && v != 0x1B).ToArray();
            for (int i = 0; i < ShieldState.MaxHeld + 5; i++)
            {
                if (downs.Length > 0 && rnd.Next(2) == 0) Key(downs[rnd.Next(downs.Length)], true);
                else Apply(new RawInput(false, MouseWheel, 0, 0, 0, 1, 2, 0), R.S.OnMouse(InputOrigin.Physical, MouseWheel, 1, 2, 0));
            }
            // ...and a release that lands in the full buffer.
            if (downs.Length > 0 && rnd.Next(2) == 0) Key(downs[rnd.Next(downs.Length)], false);
            else if (Enumerable.Range(0, 3).Where(b => _physBtn[b]).ToArray() is { Length: > 0 } bs) Button(bs[rnd.Next(bs.Length)], false);
        }

        public void Begin()
        {
            R.S.Begin(rnd.Next(50, 3001), (ShieldMode)rnd.Next(3), (ShieldKind)rnd.Next(2));
            _active = true;
        }

        public void End()
        {
            var r = R.S.End();
            _active = false;
            int kept = r.Held.Count - r.Synthesized;
            Assert.Equal(_holds, r.Held.Take(kept)); // order kept, nothing invented in between
            Assert.All(r.Held.Skip(kept), e => Assert.True(e.IsRelease));
            Assert.True(kept <= ShieldState.MaxHeld);
            Assert.Equal(_dropped, r.OverflowDropped);
            bool inFront = rnd.Next(3) != 0;
            var replay = ShieldState.ForReplay(r.Held, inFront);
            if (!inFront) Assert.All(replay, e => Assert.True(e.IsRelease)); // nothing typed into the agent's target
            foreach (var e in replay) See(e);
            _holds.Clear();
            _dropped = 0;
        }

        public void Step()
        {
            switch (rnd.Next(100))
            {
                case < 30: var vk = Vks[rnd.Next(Vks.Length)]; Key(vk, !_phys[vk]); break;
                case < 38: // autorepeat of something held down
                    var downs = Vks.Where(v => _phys[v]).ToArray();
                    if (downs.Length > 0) Key(downs[rnd.Next(downs.Length)], true);
                    break;
                case < 55: var b = rnd.Next(3); Button(b, !_physBtn[b]); break;
                case < 63: Other(); break;
                case < 68: Injected(); break;
                case < 82: if (_active) End(); else Begin(); break;
                case < 95: R.Now += rnd.Next(0, 2000); break;
                case < 97: Assert.True(R.S.Heartbeat() is >= 0 and <= ShieldState.HardCapMs || !_active); break; // the agent's progress
                case < 99: R.S.Escalate((ShieldMode)rnd.Next(3)); break; // a keyboard burst needs the mouse after all
                default: Flood(); break;
            }
        }

        /// <summary>The user lets go of everything, the agent finishes; then nothing may be down.</summary>
        public void Finish()
        {
            var order = Vks.Where(v => _phys[v]).Select(v => (Key: true, Id: (int)v))
                .Concat(Enumerable.Range(0, 3).Where(b => _physBtn[b]).Select(b => (Key: false, Id: b)))
                .OrderBy(_ => rnd.Next()).ToList();
            foreach (var (isKey, id) in order)
            {
                if (rnd.Next(3) == 0) R.Now += rnd.Next(0, 2000);
                if (isKey) Key((uint)id, false); else Button(id, false);
            }
            if (_active) End();
            for (int vk = 0; vk < 256; vk++) Assert.False(_sys[vk], $"key 0x{vk:X2} left down");
            for (int b = 0; b < 3; b++) Assert.False(_sysBtn[b], $"button {b} left down");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TenThousandRandomSessionsLeaveNothingDown(bool foreign)
    {
        var rnd = new Random(20261105);
        for (int i = 0; i < 10_000; i++)
        {
            var s = new Session(rnd, foreign);
            int steps = rnd.Next(1, 80);
            for (int k = 0; k < steps; k++) s.Step();
            s.Finish();
        }
    }
}
