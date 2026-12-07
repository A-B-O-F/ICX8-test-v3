using System;
using UnityEngine;

namespace EmotionalEntity
{
    /// <summary>The prototype's control surface. External scripts, a future experiment runner or a network
    /// layer should only need this class.</summary>
    public class EntityController
    {
        readonly BodyZoneManager body;
        readonly ITrackingSource tracking;
        readonly HapticManager haptics;
        readonly Action<CloudFrame> present;
        readonly IEventSink log;
        readonly Vector3 arenaMin, arenaMax;
        readonly float safetyMargin;
        float flash;
        bool trackingWasValid = true;

        public TrialCondition Condition { get; private set; }
        public EntityBrain Brain { get; private set; }
        public BodyZoneManager Body { get { return body; } }
        public HapticManager Haptics { get { return haptics; } }
        public ITrackingSource Tracking { get { return tracking; } }
        public IEventSink Log { get { return log; } }
        public bool EmergencyStopped { get; private set; }
        public bool UserInSafeArea { get; private set; }

        public event Action<TouchEvent> OnTouch;
        /// <summary>Hide the entity without stopping anything else, e.g. between trials.</summary>
        public bool EntityVisible = true;
        /// <summary>Manual: the entity only moves on T / H (TriggerGesture). Automatic: the condition's trigger and schedule.</summary>
        public ControlMode Control = ControlMode.Manual;
        /// <summary>Result of the last TriggerGesture or EndGesture, for the operator display.</summary>
        public string LastCommand { get; private set; }
        // Contact distances changed during the session (- / = keys, panel), kept per entity across switching.
        readonly System.Collections.Generic.Dictionary<string, Vector2> gaps = new System.Collections.Generic.Dictionary<string, Vector2>();

        /// <summary>Changes the current entity's touch and hug distance by delta metres (clamped to 0).</summary>
        public void AdjustContactGap(float delta)
        {
            if (Condition == null) return;
            BehaviorProfile b = Condition.behavior;
            b.touchGap = Mathf.Clamp(Mathf.Round((b.touchGap + delta) * 100f) / 100f, 0f, 1.5f);
            b.hugGap = Mathf.Clamp(Mathf.Round((b.hugGap + delta) * 100f) / 100f, 0f, 0.8f);
            RememberGaps();
            LastCommand = "Contact distance: touch " + b.touchGap.ToString("0.00") + " m, hug +" + b.hugGap.ToString("0.00") + " m";
            log.Mark(time0, "contact_gap", Condition.conditionId + " touch=" + b.touchGap.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                " hug=" + b.hugGap.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>Keeps panel/key changes for this entity when switching to another and back.</summary>
        public void RememberGaps()
        {
            if (Condition != null) gaps[Condition.conditionId] = new Vector2(Condition.behavior.touchGap, Condition.behavior.hugGap);
        }

        public EntityController(ITrackingSource trackingSource, BodyZoneManager bodyZones, HapticManager hapticManager,
            Action<CloudFrame> presentFrame, IEventSink sink, Vector3 arenaMinimum, Vector3 arenaMaximum, float margin)
        {
            tracking = trackingSource; body = bodyZones; haptics = hapticManager; present = presentFrame; log = sink;
            arenaMin = arenaMinimum; arenaMax = arenaMaximum; safetyMargin = margin;
            haptics.OnNote += (kind, detail) => log.Mark(time0, kind, detail);
        }

        /// <summary>Starts a condition from a private copy, so live edits never change the saved profiles.</summary>
        public void SetCondition(TrialCondition condition, double time)
        {
            if (Brain != null) Brain.Abort(time);
            RememberGaps();
            time0 = time;
            haptics.ResetOutput();
            TrialCondition copy = condition.RuntimeCopy();
            Vector2 g;
            if (gaps.TryGetValue(copy.conditionId, out g)) { copy.behavior.touchGap = g.x; copy.behavior.hugGap = g.y; }
            StartBrain(copy, time);
        }

        /// <summary>Starts a condition object directly, without the private copy.</summary>
        public void SetConditionNoCopy(TrialCondition condition, double time) { StartBrain(condition, time); }

        void StartBrain(TrialCondition condition, double time)
        {
            Condition = condition;
            Brain = new EntityBrain(Condition, body) { ManualOnly = Control == ControlMode.Manual };
            Brain.OnTouch += HandleTouch;
            Brain.OnState += (a, b) => log.Mark(time0, "state", a + ">" + b);
            Brain.OnInteraction += s => log.Mark(time0, "interaction", s);
            log.Mark(time, "condition", Condition.conditionId + " seed=" + Condition.seed);
        }
        double time0;

        /// <summary>One operator gesture: approach, stay on the body for the condition's manualTouchSeconds /
        /// manualHugSeconds, then return home. Returns false (and says why in LastCommand) if it cannot start now.</summary>
        public bool TriggerGesture(GestureType gesture, BodyZone zone)
        {
            double now = time0;
            if (Brain == null) { LastCommand = gesture + " ignored: no condition"; return false; }
            if (EmergencyStopped) { LastCommand = gesture + " ignored: emergency stop is on (C to clear)"; log.Mark(now, "operator_gesture_rejected", "emergency_stop"); return false; }
            string reason;
            bool ok = Brain.RequestGesture(gesture, zone, now, out reason);
            LastCommand = ok ? gesture + " started (" + Brain.GestureSeconds.ToString("0.#") + " s)" : gesture + " ignored, " + reason;
            if (!ok) log.Mark(now, "operator_gesture_rejected", gesture + ": " + reason);
            return ok;
        }

        /// <summary>Operator "let go now": ends the current touch or hug early and sends the entity home.</summary>
        public bool EndGesture()
        {
            if (Brain == null) return false;
            bool ok = Brain.EndGesture(time0);
            LastCommand = ok ? "Ended early, returning home" : "Nothing to end (" + Brain.State + ")";
            if (ok) log.Mark(time0, "operator_end_gesture", "");
            return ok;
        }

        /// <summary>Stops all output at once and sends the entity away. Must be cleared by an operator.</summary>
        public void EmergencyStop(double time)
        {
            if (EmergencyStopped) return;
            EmergencyStopped = true;
            haptics.EmergencyStop();
            if (Brain != null) Brain.Abort(time);
            log.Mark(time, "emergency_stop", "");
        }

        public void ClearEmergencyStop(double time)
        {
            EmergencyStopped = false;
            haptics.Resume();
            log.Mark(time, "emergency_clear", "");
        }

        public void Tick(double time, float dt)
        {
            time0 = time;
            tracking.Tick(dt);
            body.Update(tracking, dt);
            if (Brain == null) return;

            Vector3 h = body.Head;
            UserInSafeArea = arenaMax == arenaMin ||
                (h.x > arenaMin.x + safetyMargin && h.x < arenaMax.x - safetyMargin &&
                 h.z > arenaMin.z + safetyMargin && h.z < arenaMax.z - safetyMargin);
            if (body.HeadValid != trackingWasValid)
            {
                log.Mark(time, "tracking", body.HeadValid ? "restored" : "lost");
                trackingWasValid = body.HeadValid;
            }

            Brain.ManualOnly = Control == ControlMode.Manual;
            var input = new BrainInput
            {
                TrackingValid = body.HeadValid,
                ContactAllowed = body.HeadValid && UserInSafeArea && !EmergencyStopped
            };
            Brain.Tick(time, dt, input);
            haptics.Tick(time, dt, Brain, Condition.stimulus, input.ContactAllowed);

            flash = Mathf.MoveTowards(flash, Brain.State == EntityState.Contact || Brain.State == EntityState.Hold ? Brain.Envelope : 0f, dt * 6f);
            Pose t = body.TorsoPose;
            VisualParams vp = VisualParams.From(Condition.visual);
            vp.HugRadius += Condition.behavior.hugGap;
            present(new CloudFrame
            {
                Visible = EntityVisible ? 1 : 0,
                Visual = vp,
                State = new EntityVisualState
            {
                Time = time,
                Center = Brain.Position,
                TouchWeight = Brain.TouchWeight,
                HugWeight = Brain.HugWeight,
                ContactFlash = flash,
                Agitation = Brain.Agitation,
                ContactPoint = body.ZonePosition(Brain.TargetZone),
                HugCenter = t.position,
                HugRight = t.rotation * Vector3.right,
                HugUp = t.rotation * Vector3.up,
                HugForward = t.rotation * Vector3.forward,
                HeadPosition = body.Head,
                LeftHand = body.ZonePosition(BodyZone.LeftHand),
                RightHand = body.ZonePosition(BodyZone.RightHand),
                HandForce = Condition.behavior.handForce
            }
            });
        }

        void HandleTouch(TouchEvent e)
        {
            log.Touch(e, haptics.Peak);
            if (OnTouch != null) OnTouch(e);
        }
    }
}
