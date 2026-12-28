using System.Numerics;

namespace Jarvis.App;

// v5.2 volumetric-style AI avatar (honest scope): the modest
// normal-man / normal-woman GLB (Microsoft Rocketbox, MIT, shirt +
// pant) stands at centre instead of the core, animated
// procedurally on the mesh vertices — breathing, head look,
// blink, listening lean, thinking tilt, speaking nod + hand
// gesture, and lip-sync jaw/mouth driven by the real Piper voice
// amplitude envelope. It is NOT true volumetric capture and the
// GLB has no facial blendshapes; motion is code deformation.
public sealed class AvatarAnimator
{
    public string Who = "man";            // man | woman
    public float Mouth;                   // 0..1 lip-sync opening
    public float Blink;                   // 0..1 eyelid closure
    public float HeadYaw, HeadPitch;      // radians, small
    public float Gesture;                 // 0..1 hand/arm lift
    public float Breath;                  // -1..1 chest breath
    public float Bob;                     // scene px vertical bob
    public float Sway;                    // radians whole-body sway
    double _t;
    float _mouth, _gesture, _yaw, _pitch;
    // v5.9.0 Call Mode avatar: saamne hil-dul ke baat kare.
    public bool CallModeOn;
    double _bargeT = -10; // time of last barge-in (interrupt reaction)
    public void NotifyBargeIn() => _bargeT = _t;
    public bool BargeReacting => _t - _bargeT < 0.9;

    public static float BlinkAt(double t)
    {
        t = FriendlyError.Finite(t);
        double phase = Math.Abs(t) % 3.7;
        if (phase > 0.24) return 0f;
        return (float)Math.Sin(phase / 0.24 * Math.PI); // close+open
    }
    // Piper amplitude (0..1 RMS envelope) -> mouth opening with a
    // noise floor so silence closes the mouth fully.
    public static float MouthForAmplitude(float amp) =>
        Math.Clamp((FriendlyError.Finite(amp) - 0.04f) * 2.6f, 0f, 1f);

    public void Update(double dt, JarvisState state, float amplitude,
                       float micLevel)
    {
        dt = Math.Clamp(FriendlyError.Finite(dt), 0, 0.25);
        amplitude = Math.Clamp(FriendlyError.Finite(amplitude), 0f, 1f);
        micLevel = Math.Clamp(FriendlyError.Finite(micLevel), 0f, 1f);
        _t += dt;
        Blink = BlinkAt(_t);
        Breath = (float)Math.Sin(_t * 1.55);
        float yawT, pitchT, gestureT, mouthT = 0f;
        switch (state)
        {
            case JarvisState.Listening:
                // lean in, head tilted, eyes on the speaker; slight
                // nod with the user's voice level (call: lean more)
                yawT = 0.10f * (float)Math.Sin(_t * 0.5);
                pitchT = (CallModeOn ? 0.12f : 0.07f) + micLevel * 0.06f;
                gestureT = CallModeOn ? 0.20f : 0.12f;
                Bob = -3f - micLevel * 4f;
                break;
            case JarvisState.Thinking:
                // look up-side, slow head sway, hand rises a little
                yawT = 0.34f + 0.06f * (float)Math.Sin(_t * 0.8);
                pitchT = -0.13f;
                gestureT = CallModeOn ? 0.48f : 0.38f;
                Bob = (float)Math.Sin(_t * 1.1) * 2f;
                break;
            case JarvisState.Speaking:
                mouthT = MouthForAmplitude(amplitude);
                // nod + gesture follow the voice energy
                yawT = 0.14f * (float)Math.Sin(_t * 0.9);
                pitchT = 0.03f + mouthT * 0.05f *
                         (float)Math.Sin(_t * 7.0);
                gestureT = (CallModeOn ? 0.45f : 0.35f) + 0.45f * mouthT;
                Bob = (float)Math.Sin(_t * 2.3) * (CallModeOn ? 4f : 3f);
                break;
            default: // Idle / Object: calm idle, look around slowly
                yawT = 0.16f * (float)Math.Sin(_t * 0.32);
                pitchT = 0.02f * (float)Math.Sin(_t * 0.47 + 1.3);
                gestureT = 0.05f + 0.04f * (float)Math.Sin(_t * 0.6);
                Bob = Breath * 2.5f;
                break;
        }
        // Barge-in reaction: interrupted -> mouth shuts fast, head
        // lifts toward the user, hand up ("haan, bolo"), small step
        // back bob. Fades over ~0.9 s into listening lean.
        if (BargeReacting)
        {
            float w = 1f - (float)((_t - _bargeT) / 0.9);
            mouthT = 0f;
            yawT *= 1f - w; pitchT = pitchT * (1f - w) + (-0.06f) * w;
            gestureT = Math.Max(gestureT, 0.75f * w);
            Bob += 5f * w;
        }
        float k = Math.Clamp((float)dt * 6f, 0f, 1f);
        _yaw += (yawT - _yaw) * k;
        _pitch += (pitchT - _pitch) * k;
        _gesture += (gestureT - _gesture) * Math.Clamp((float)dt * 4f, 0, 1);
        // mouth: fast attack, slightly slower release (speech-like)
        float mk = Math.Clamp((float)dt * (mouthT > _mouth ? 22f : 13f),
                              0f, 1f);
        _mouth += (mouthT - _mouth) * mk;
        HeadYaw = _yaw; HeadPitch = _pitch;
        Gesture = _gesture; Mouth = _mouth;
        Sway = 0.018f * (float)Math.Sin(_t * 0.55);
    }

    // Centre camera: front, gentle 3/4 from head yaw only; the
    // locked blue core returns untouched in core mode.
    public (float rotY, float rotX, float scale) Camera() =>
        (-0.16f + Sway, 0.07f, 1.16f);

    public void ApplyTo(HologramState holo)
    {
        var (ry, rx, sc) = Camera();
        holo.RotY = ry; holo.RotX = rx; holo.ScaleFactor = sc;
        holo.PanY = Bob; holo.Build = 1f; holo.SpinPaused = true;
        holo.StillTime = 0; // always animating: LOD + no static cache
        holo.IsAvatar = true;
        holo.AvatarMouth = Mouth; holo.AvatarBlink = Blink;
        holo.AvatarHeadYaw = HeadYaw; holo.AvatarHeadPitch = HeadPitch;
        holo.AvatarGesture = Gesture; holo.AvatarBreath = Breath;
        holo.SuppressLabel = true;
    }

    // Vertex deformation on the normalized human GLB (height 2.3,
    // y -1.15..1.15, face toward +Z). Head rotates about the neck,
    // jaw band drops with the mouth, arms/hands lift with gesture,
    // chest breathes. Everything else is untouched.
    public static Vector3 Deform(Vector3 v, float mouth, float headYaw,
                                 float headPitch, float gesture,
                                 float breath)
    {
        // breathing chest
        if (v.Y is > -0.05f and < 0.62f)
        {
            float f = 1f + breath * 0.012f *
                      MathF.Sin((v.Y + 0.05f) / 0.67f * MathF.PI);
            v.X *= f; v.Z *= f;
        }
        // hand/arm gesture: outer lower vertices lift + come forward
        float ax = Math.Abs(v.X);
        if (ax > 0.42f && v.Y < 0.35f && gesture > 0.01f)
        {
            float w = Math.Clamp((ax - 0.42f) / 0.35f, 0f, 1f) *
                      Math.Clamp((0.35f - v.Y) / 0.9f, 0f, 1f);
            v.Y += gesture * 0.16f * w;
            v.Z += gesture * 0.10f * w;
        }
        // head look about the neck pivot, blended in above shoulders
        if (v.Y > 0.55f && (Math.Abs(headYaw) > 0.001f ||
                            Math.Abs(headPitch) > 0.001f))
        {
            float w = Math.Clamp((v.Y - 0.55f) / 0.30f, 0f, 1f);
            var pivot = new Vector3(0, 0.72f, 0);
            var p = v - pivot;
            float cy = MathF.Cos(headYaw * w), sy = MathF.Sin(headYaw * w);
            p = new Vector3(p.X * cy + p.Z * sy, p.Y,
                            -p.X * sy + p.Z * cy);
            float cp = MathF.Cos(headPitch * w),
                  sp = MathF.Sin(headPitch * w);
            p = new Vector3(p.X, p.Y * cp - p.Z * sp,
                            p.Y * sp + p.Z * cp);
            v = pivot + p;
        }
        // jaw drop: front lower-face band moves down with lip-sync
        if (mouth > 0.01f && v.Z > 0.02f && v.Y is > 0.78f and < 0.96f)
        {
            float band = MathF.Sin((v.Y - 0.78f) / 0.18f * MathF.PI);
            float front = Math.Clamp(v.Z / 0.16f, 0f, 1f);
            float centre = Math.Clamp(1f - Math.Abs(v.X) / 0.17f, 0f, 1f);
            v.Y -= mouth * 0.045f * band * front * centre;
            v.Z += mouth * 0.012f * band * front * centre;
        }
        return v;
    }

    // v5.9.0 selftest: animation states move the right way.
    public static List<string> SelfTest()
    {
        var f = new List<string>();
        void C(string n, bool ok) { if (!ok) f.Add(n); }
        var a = new AvatarAnimator { CallModeOn = true };
        for (int i = 0; i < 60; i++) a.Update(1.0 / 30, JarvisState.Speaking, 0.6f, 0f);
        C("avatar-call-lipsync", a.Mouth > 0.3f && a.Gesture > 0.4f);
        float speakMouth = a.Mouth;
        a.NotifyBargeIn();
        for (int i = 0; i < 10; i++) a.Update(1.0 / 30, JarvisState.Listening, 0f, 0.4f);
        C("avatar-call-barge", a.Mouth < speakMouth * 0.5f && a.Gesture > 0.3f);
        var b = new AvatarAnimator { CallModeOn = true };
        for (int i = 0; i < 90; i++) b.Update(1.0 / 30, JarvisState.Listening, 0f, 0.5f);
        C("avatar-call-listen-lean", b.HeadPitch > 0.08f && b.Mouth < 0.05f);
        var c = new AvatarAnimator { CallModeOn = true };
        for (int i = 0; i < 90; i++) c.Update(1.0 / 30, JarvisState.Thinking, 0f, 0f);
        C("avatar-call-thinking", Math.Abs(c.HeadYaw) > 0.2f && c.HeadPitch < -0.05f);
        var d = new AvatarAnimator();
        float breath1 = 0, breath2 = 0;
        for (int i = 0; i < 30; i++) { d.Update(1.0 / 30, JarvisState.Idle, 0f, 0f); breath1 = d.Breath; }
        for (int i = 0; i < 60; i++) { d.Update(1.0 / 30, JarvisState.Idle, 0f, 0f); breath2 = d.Breath; }
        C("avatar-idle-breath-blink", Math.Abs(breath1 - breath2) > 0.3f &&
            BlinkAt(0.12) > 0.8f && BlinkAt(2.0) == 0f);
        return f;
    }

    // Command parse: avatar mode / core mode / avatar man|woman.
    // Returns (handled, enable, who) — who null keeps current.
    public static (bool handled, bool enable, string? who) ParseCommand(
        string q)
    {
        string t = (q ?? "").ToLowerInvariant().Trim().TrimEnd('.', '!', '?').Trim();
        return t switch
        {
            "avatar mode" or "avatar on" or "show avatar" or
            "volumetric avatar" or "ai avatar" => (true, true, null),
            "core mode" or "avatar off" or "hide avatar" or
            "back to core mode" => (true, false, null),
            "avatar man" or "male avatar" or "man avatar" =>
                (true, true, "man"),
            "avatar woman" or "female avatar" or "woman avatar" or
            "avatar girl" => (true, true, "woman"),
            _ => (false, false, null),
        };
    }
}
