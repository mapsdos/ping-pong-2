using System.Collections.Generic;
using Meta.XR.MRUtilityKit;
using UnityEngine;

/// <summary>
/// Draws 3D strokes while holding a three-finger pinch (thumb + index + middle).
/// Pencil appears on pinch; ink is only added while the tip overlaps a runtime
/// MRUK/EffectMesh surface. Finished strokes disappear after a delay; circular
/// strokes spawn the currently selected portal prefab.
/// </summary>
public class DrawWhileThreePinch : MonoBehaviour
{
    public enum TrackedHand
    {
        Left = OVRPlugin.Hand.HandLeft,
        Right = OVRPlugin.Hand.HandRight
    }

    /// <summary>
    /// Future portal picker can change this. For now only Speed is wired.
    /// </summary>
    public enum PortalType
    {
        Speed = 0
        // Add more types later (e.g. Gravity, Bounce) and map them in GetPortalPrefab.
    }

    struct TimedStroke
    {
        public LineRenderer line;
        public float destroyAt;
    }

    [Header("Hand")]
    public TrackedHand hand = TrackedHand.Right;

    [Header("Pointer (Pencil)")]
    public Transform pencilRoot;
    public Transform pencilTip;

    [Header("Drawing")]
    public LineRenderer linePrefab;
    public float minDistance = 0.01f;
    public float lineWidth = 0.004f;
    [Tooltip("Finished strokes are destroyed after this many seconds.")]
    public float strokeLifetimeSeconds = 3f;

    [Header("Surface Contact")]
    [Tooltip("Only draw while the tip is near MRUK/EffectMesh colliders (walls, furniture, global mesh).")]
    public bool requireSurfaceContact = true;

    [Tooltip("SphereCast radius used to find the wall.")]
    public float surfaceProbeRadius = 0.02f;

    [Tooltip("Max cast length when searching for a surface.")]
    public float surfaceCastDistance = 0.12f;

    [Tooltip("Tip must stay within this distance of the wall. Farther = stop drawing (no air ink).")]
    public float maxSurfaceGap = 0.035f;

    [Tooltip("Brief miss tolerance while still within maxSurfaceGap (seconds).")]
    public float surfaceLostGraceSeconds = 0.12f;

    [Tooltip("Smooth the ink point on the wall (higher = smoother, more lag).")]
    public float drawPointSmoothing = 0.35f;

    [Tooltip("Smooth surface normal to avoid spike jumps.")]
    public float surfaceNormalSmoothing = 0.25f;

    [Tooltip("Max ink movement per frame; clamps spikes.")]
    public float maxDrawPointStep = 0.025f;

    [Tooltip("Optional. Leave as Everything — room colliders are filtered by MRUKAnchor/MeshCollider, not by layer.")]
    public LayerMask surfaceLayers = ~0;

    [Header("Circle → Portal")]
    public CircleRecognizer circleRecognizer;
    [Tooltip("Which portal kind the next circle will create. Change this later from UI.")]
    public PortalType activePortalType = PortalType.Speed;
    public GameObject speedPortalPrefab;
    [Tooltip("Multiplies the drawn circle diameter. 1 = portal matches the circle size.")]
    public float portalDiameterScale = 1f;
    [Tooltip("Added to the target diameter in meters after scale. Tunable at runtime.")]
    public float portalDiameterOffset = 0f;
    [Tooltip("Extra rotation applied in portal local space after facing the room.")]
    public Vector3 portalEulerOffset = Vector3.zero;
    [Tooltip("Position nudge in portal local space (X = right on wall, Y = up on wall, Z = into room). Same meaning on every surface.")]
    public Vector3 portalPositionOffset = Vector3.zero;
    [Tooltip("Nudge portal off the wall along the surface normal (world), independent of euler offset.")]
    public float portalSurfaceOffset = 0.02f;

    [Header("Portal Spawn Debug (read-only at runtime)")]
    [SerializeField] Vector3 lastCircleCenter;
    [SerializeField] float lastCircleRadius;
    [SerializeField] float lastCircleDiameter;
    [SerializeField] float lastTargetDiameter;
    [SerializeField] float lastAppliedScale;
    [SerializeField] Vector3 lastPortalLocalOffsetApplied;
    [SerializeField] Vector3 lastPortalWorldPosition;

    [Header("Three-Pinch Detection")]
    [Tooltip("PinchStrength needed on index+middle to START drawing.")]
    [Range(0.1f, 1f)]
    public float pinchEnterThreshold = 0.55f;

    [Tooltip("While drawing, index can drop to this before ending the stroke.")]
    [Range(0.05f, 1f)]
    public float indexHoldThreshold = 0.35f;

    [Tooltip("While drawing, only end because of middle if middle is confidently tracked AND below this.")]
    [Range(0.05f, 1f)]
    public float middleReleaseThreshold = 0.25f;

    [Tooltip("If middle tip is farther than this from thumb tip (and middle is high-confidence), release.")]
    public float middleReleaseDistance = 0.055f;

    [Tooltip("Hard stop: thumb-index tips farther than this ends the stroke.")]
    public float thumbIndexReleaseDistance = 0.05f;

    [Tooltip("Frames middle must be clearly open before ending (avoids flicker when occluded).")]
    [Range(1, 30)]
    public int middleReleaseConfirmFrames = 8;

    [Header("Stabilization")]
    public float rotationSmoothing = 0.25f;
    public float positionSmoothing = 0.25f;
    public Vector3 pencilModelEulerOffset = new Vector3(90f, 0f, 0f);
    public Vector3 gripAngleOffset = new Vector3(-12.25f, -6.6f, 0.0f);
    public Vector3 gripLocalOffset = new Vector3(0f, -0.07f, 0.01f);
    public float pinchInward = 0.005f;

    [Header("Debug")]
    public bool showDebugLogs = true;
    public float statusLogInterval = 2f;

    LineRenderer current;
    readonly List<Vector3> points = new();
    readonly List<TimedStroke> _timedStrokes = new();
    bool wasPinching;
    bool wasTouchingSurface;
    Quaternion smoothedRotation = Quaternion.identity;
    bool hasSmoothedRotation;
    Vector3 smoothedPosition;
    bool hasSmoothedPosition;
    int middleClearOpenFrames;
    Vector3 _lastSurfaceNormal = Vector3.up;
    Vector3 _smoothedSurfaceNormal = Vector3.up;
    Vector3 _lastContactPoint;
    Vector3 _smoothedDrawPoint;
    bool _hasSmoothedDrawPoint;
    Collider _lastSurfaceCollider;
    float _surfaceLostTimer;

    Transform _trackingSpace;
    OVRPlugin.HandState _handState = new OVRPlugin.HandState();
    float _nextStatusLog;
    bool _loggedReady;
    bool _useOpenXRBones;
    readonly Collider[] _overlapHits = new Collider[16];
    Collider _tipCollider;

    OVRPlugin.BoneId _thumbTipId;
    OVRPlugin.BoneId _indexTipId;
    OVRPlugin.BoneId _middleTipId;
    OVRPlugin.BoneId _thumbBaseId;
    OVRPlugin.BoneId _indexBaseId;
    OVRPlugin.BoneId _middleBaseId;

    void Start()
    {
        var rig = FindAnyObjectByType<OVRCameraRig>();
        _trackingSpace = rig != null ? rig.trackingSpace : null;

        ResolveBoneIds();
        if (pencilTip != null)
            _tipCollider = pencilTip.GetComponent<Collider>();

        if (circleRecognizer == null)
            circleRecognizer = GetComponent<CircleRecognizer>() ?? gameObject.AddComponent<CircleRecognizer>();

        SetPencilVisible(false);

        Debug.Log(
            $"[DrawWhileThreePinch] Ready. portalType={activePortalType}, " +
            $"speedPortal={(speedPortalPrefab != null)}, strokeLifetime={strokeLifetimeSeconds}s",
            this);
        _loggedReady = true;
    }

    void ResolveBoneIds()
    {
        _useOpenXRBones = OVRPlugin.HandSkeletonVersion == OVRHandSkeletonVersion.OpenXR
                          || OVRRuntimeSettings.Instance.HandSkeletonVersion == OVRHandSkeletonVersion.OpenXR;

        if (_useOpenXRBones)
        {
            _thumbTipId = OVRPlugin.BoneId.XRHand_ThumbTip;
            _indexTipId = OVRPlugin.BoneId.XRHand_IndexTip;
            _middleTipId = OVRPlugin.BoneId.XRHand_MiddleTip;
            _thumbBaseId = OVRPlugin.BoneId.XRHand_ThumbMetacarpal;
            _indexBaseId = OVRPlugin.BoneId.XRHand_IndexProximal;
            _middleBaseId = OVRPlugin.BoneId.XRHand_MiddleProximal;
        }
        else
        {
            _thumbTipId = OVRPlugin.BoneId.Hand_ThumbTip;
            _indexTipId = OVRPlugin.BoneId.Hand_IndexTip;
            _middleTipId = OVRPlugin.BoneId.Hand_MiddleTip;
            _thumbBaseId = OVRPlugin.BoneId.Hand_Thumb1;
            _indexBaseId = OVRPlugin.BoneId.Hand_Index1;
            _middleBaseId = OVRPlugin.BoneId.Hand_Middle1;
        }
    }

    void Update()
    {
        if (!_loggedReady) return;

        CleanupExpiredStrokes();

        bool gotState = OVRPlugin.GetHandState(
            OVRPlugin.Step.Render,
            (OVRPlugin.Hand)hand,
            ref _handState);

        bool tracked = gotState &&
                       (_handState.Status & OVRPlugin.HandStatus.HandTracked) != 0;

        float indexPinch = gotState ? GetPinch(OVRPlugin.HandFinger.Index) : -1f;
        float middlePinch = gotState ? GetPinch(OVRPlugin.HandFinger.Middle) : -1f;
        bool middleReliable = gotState && IsFingerHighConfidence(OVRPlugin.HandFinger.Middle);

        if (showDebugLogs && Time.unscaledTime >= _nextStatusLog)
        {
            _nextStatusLog = Time.unscaledTime + statusLogInterval;
            Debug.Log(
                $"[DrawWhileThreePinch] tracked={tracked} index={indexPinch:F2} middle={middlePinch:F2} " +
                $"middleReliable={middleReliable} pinching={wasPinching} touching={wasTouchingSurface}",
                this);
        }

        if (!tracked)
        {
            if (wasPinching)
                StopPinching();
            return;
        }

        bool pinching = EvaluatePinching(indexPinch, middlePinch, middleReliable);

        if (pinching && !wasPinching)
        {
            if (showDebugLogs) Debug.Log("[DrawWhileThreePinch] Pencil out (pinch)", this);
            SetPencilVisible(true);
            middleClearOpenFrames = 0;
            hasSmoothedRotation = false;
            hasSmoothedPosition = false;
            wasTouchingSurface = false;
            _surfaceLostTimer = 0f;
            _hasSmoothedDrawPoint = false;
        }
        else if (!pinching && wasPinching)
        {
            if (showDebugLogs) Debug.Log("[DrawWhileThreePinch] Pencil away (pinch end)", this);
            StopPinching();
            return;
        }

        wasPinching = pinching;
        if (!pinching) return;

        if (!TryUpdatePencilFromThreeFingers(middleReliable))
            return;

        Vector3 tipPos = pencilTip != null ? pencilTip.position : smoothedPosition;
        Vector3 contactPoint = tipPos;
        bool touching = !requireSurfaceContact || TryResolveSurfaceDrawPoint(tipPos, out contactPoint);

        bool strokeActive = current != null;
        if (touching && !strokeActive)
        {
            if (showDebugLogs) Debug.Log("[DrawWhileThreePinch] Start stroke (surface)", this);
            BeginStroke();
            _hasSmoothedDrawPoint = false;
        }
        else if (!touching && strokeActive)
        {
            if (showDebugLogs) Debug.Log("[DrawWhileThreePinch] End stroke (left surface)", this);
            EndStroke();
            _hasSmoothedDrawPoint = false;
        }

        wasTouchingSurface = touching;
        if (!touching || current == null) return;

        AddPoint(StabilizeDrawPoint(contactPoint));
    }

    Vector3 StabilizeDrawPoint(Vector3 rawPoint)
    {
        if (!_hasSmoothedDrawPoint)
        {
            _smoothedDrawPoint = rawPoint;
            _hasSmoothedDrawPoint = true;
            return rawPoint;
        }

        Vector3 target = rawPoint;
        Vector3 delta = target - _smoothedDrawPoint;
        float maxStep = Mathf.Max(0.001f, maxDrawPointStep);
        if (delta.magnitude > maxStep)
            target = _smoothedDrawPoint + delta.normalized * maxStep;

        if (drawPointSmoothing > 0f)
        {
            float t = 1f - Mathf.Exp(-drawPointSmoothing / Mathf.Max(Time.deltaTime, 1e-6f));
            _smoothedDrawPoint = Vector3.Lerp(_smoothedDrawPoint, target, t);
        }
        else
        {
            _smoothedDrawPoint = target;
        }

        return _smoothedDrawPoint;
    }

    void CleanupExpiredStrokes()
    {
        float now = Time.time;
        for (int i = _timedStrokes.Count - 1; i >= 0; i--)
        {
            if (now < _timedStrokes[i].destroyAt)
                continue;

            if (_timedStrokes[i].line != null)
                Destroy(_timedStrokes[i].line.gameObject);
            _timedStrokes.RemoveAt(i);
        }
    }

    bool EvaluatePinching(float indexPinch, float middlePinch, bool middleReliable)
    {
        bool thumbIndexStillTogether =
            TryGetBoneWorldPos(_thumbTipId, out Vector3 thumbTip) &&
            TryGetBoneWorldPos(_indexTipId, out Vector3 indexTip) &&
            Vector3.Distance(thumbTip, indexTip) <= thumbIndexReleaseDistance;

        if (!wasPinching)
        {
            return indexPinch >= pinchEnterThreshold &&
                   middlePinch >= pinchEnterThreshold &&
                   thumbIndexStillTogether;
        }

        if (!thumbIndexStillTogether || indexPinch < indexHoldThreshold)
        {
            middleClearOpenFrames = 0;
            return false;
        }

        if (!middleReliable)
        {
            middleClearOpenFrames = 0;
            return true;
        }

        bool middleClearlyOpen = middlePinch < middleReleaseThreshold;
        if (TryGetBoneWorldPos(_middleTipId, out Vector3 middleTip))
        {
            float d = Vector3.Distance(thumbTip, middleTip);
            if (d > middleReleaseDistance)
                middleClearlyOpen = true;
            else if (middlePinch >= middleReleaseThreshold)
                middleClearlyOpen = false;
        }

        if (middleClearlyOpen)
        {
            middleClearOpenFrames++;
            if (middleClearOpenFrames >= middleReleaseConfirmFrames)
                return false;
            return true;
        }

        middleClearOpenFrames = 0;
        return true;
    }

    bool TryUpdatePencilFromThreeFingers(bool middleReliable)
    {
        if (!TryGetBoneWorldPos(_thumbTipId, out Vector3 thumbTip)) return false;
        if (!TryGetBoneWorldPos(_indexTipId, out Vector3 indexTip)) return false;
        if (!TryGetBoneWorldPos(_thumbBaseId, out Vector3 thumbBase)) return false;
        if (!TryGetBoneWorldPos(_indexBaseId, out Vector3 indexBase)) return false;

        Vector3 middleTip = default;
        Vector3 middleBase = default;
        bool haveMiddle = middleReliable &&
                          TryGetBoneWorldPos(_middleTipId, out middleTip) &&
                          TryGetBoneWorldPos(_middleBaseId, out middleBase);

        Vector3 gripMid = haveMiddle
            ? (thumbTip + indexTip + middleTip) / 3f
            : (thumbTip + indexTip) * 0.5f;

        Vector3 thumbDir = thumbTip - thumbBase;
        Vector3 indexDir = indexTip - indexBase;
        if (thumbDir.sqrMagnitude < 1e-6f || indexDir.sqrMagnitude < 1e-6f) return false;
        thumbDir.Normalize();
        indexDir.Normalize();

        Vector3 forward = thumbDir + indexDir;
        if (haveMiddle)
        {
            Vector3 middleDir = middleTip - middleBase;
            if (middleDir.sqrMagnitude > 1e-6f)
            {
                middleDir.Normalize();
                forward += middleDir;
            }
        }

        if (forward.sqrMagnitude < 1e-6f) forward = indexDir;
        forward.Normalize();

        Vector3 palmNormal = Vector3.Cross(indexDir, thumbDir);
        if (palmNormal.sqrMagnitude < 1e-6f)
            palmNormal = ToWorldRotation(_handState.RootPose.Orientation) * Vector3.up;
        palmNormal.Normalize();

        Vector3 handUp = ToWorldRotation(_handState.RootPose.Orientation) * Vector3.up;
        if (Vector3.Dot(Vector3.Cross(forward, palmNormal), handUp) < 0f)
            palmNormal = -palmNormal;

        Quaternion targetRot = Quaternion.LookRotation(forward, palmNormal);
        if (pencilModelEulerOffset != Vector3.zero)
            targetRot *= Quaternion.Euler(pencilModelEulerOffset);
        if (gripAngleOffset != Vector3.zero)
            targetRot *= Quaternion.Euler(gripAngleOffset);

        Vector3 targetPos = gripMid + palmNormal * pinchInward + targetRot * gripLocalOffset;

        if (!hasSmoothedRotation)
        {
            smoothedRotation = targetRot;
            hasSmoothedRotation = true;
        }
        else if (rotationSmoothing > 0f)
        {
            float t = 1f - Mathf.Exp(-rotationSmoothing / Mathf.Max(Time.deltaTime, 1e-6f));
            smoothedRotation = Quaternion.Slerp(smoothedRotation, targetRot, t);
        }
        else
        {
            smoothedRotation = targetRot;
        }

        if (!hasSmoothedPosition)
        {
            smoothedPosition = targetPos;
            hasSmoothedPosition = true;
        }
        else if (positionSmoothing > 0f)
        {
            float t = 1f - Mathf.Exp(-positionSmoothing / Mathf.Max(Time.deltaTime, 1e-6f));
            smoothedPosition = Vector3.Lerp(smoothedPosition, targetPos, t);
        }
        else
        {
            smoothedPosition = targetPos;
        }

        if (pencilRoot != null)
            pencilRoot.SetPositionAndRotation(smoothedPosition, smoothedRotation);

        return true;
    }

    bool TryResolveSurfaceDrawPoint(Vector3 tipPos, out Vector3 contactPoint)
    {
        contactPoint = tipPos;

        // Hard stop: if we already know the wall plane and the tip is clearly away, stop ink.
        if (current != null || wasTouchingSurface)
        {
            float gap = Mathf.Abs(Vector3.Dot(tipPos - _lastContactPoint, _smoothedSurfaceNormal));
            if (gap > maxSurfaceGap)
            {
                _surfaceLostTimer = surfaceLostGraceSeconds + 1f;
                return false;
            }
        }

        if (TryCastToNearbySurface(tipPos, out RaycastHit hit))
        {
            float gap = hit.distance;
            // SphereCast distance is to sphere touch; treat as gap.
            if (gap <= maxSurfaceGap + surfaceProbeRadius)
            {
                ApplySurfaceHit(hit.collider, hit.point, hit.normal);
                // Stable ink: project tip onto the hit plane (follows pencil path, not mesh jitter).
                contactPoint = ProjectOntoPlane(tipPos, hit.point, _smoothedSurfaceNormal);
                _surfaceLostTimer = 0f;
                return true;
            }
        }

        // Tip overlapping the collider volume.
        if (IsTipOverlappingRoomSurface(tipPos, out Collider overlapped))
        {
            Vector3 intoWall = -GetStableNormal();
            if (Physics.Raycast(
                    tipPos - intoWall * 0.02f,
                    intoWall,
                    out RaycastHit overlapHit,
                    maxSurfaceGap + 0.05f,
                    surfaceLayers,
                    QueryTriggerInteraction.Ignore) &&
                IsRoomSurfaceCollider(overlapHit.collider))
            {
                ApplySurfaceHit(overlapHit.collider, overlapHit.point, overlapHit.normal);
                contactPoint = ProjectOntoPlane(tipPos, overlapHit.point, _smoothedSurfaceNormal);
                _surfaceLostTimer = 0f;
                return true;
            }

            // Overlapping but ray failed: keep previous plane projection if still close.
            if (_lastSurfaceCollider != null)
            {
                float gap = Mathf.Abs(Vector3.Dot(tipPos - _lastContactPoint, _smoothedSurfaceNormal));
                if (gap <= maxSurfaceGap)
                {
                    contactPoint = ProjectOntoPlane(tipPos, _lastContactPoint, _smoothedSurfaceNormal);
                    _surfaceLostTimer = 0f;
                    return true;
                }
            }
        }

        // Short grace only if still within maxSurfaceGap of the plane AND a ray still finds the wall.
        if (current == null && !wasTouchingSurface)
            return false;

        float planeGap = Mathf.Abs(Vector3.Dot(tipPos - _lastContactPoint, _smoothedSurfaceNormal));
        if (planeGap > maxSurfaceGap)
            return false;

        _surfaceLostTimer += Time.deltaTime;
        if (_surfaceLostTimer > surfaceLostGraceSeconds)
            return false;

        Vector3 dir = -GetStableNormal();
        if (Physics.Raycast(
                tipPos,
                dir,
                out RaycastHit graceHit,
                maxSurfaceGap + 0.08f,
                surfaceLayers,
                QueryTriggerInteraction.Ignore) &&
            IsRoomSurfaceCollider(graceHit.collider))
        {
            ApplySurfaceHit(graceHit.collider, graceHit.point, graceHit.normal);
            contactPoint = ProjectOntoPlane(tipPos, graceHit.point, _smoothedSurfaceNormal);
            return true;
        }

        // Last-resort micro-flicker: stay on plane, never advance into air along the normal.
        contactPoint = ProjectOntoPlane(tipPos, _lastContactPoint, _smoothedSurfaceNormal);
        return true;
    }

    bool TryCastToNearbySurface(Vector3 tipPos, out RaycastHit bestHit)
    {
        bestHit = default;
        float radius = Mathf.Max(0.004f, surfaceProbeRadius);
        Vector3 stableIntoWall = -GetStableNormal();

        Vector3[] castDirs =
        {
            stableIntoWall,
            -stableIntoWall,
            pencilTip != null ? pencilTip.forward : Vector3.zero,
            pencilTip != null ? -pencilTip.forward : Vector3.zero
        };

        float bestScore = float.MaxValue;
        bool found = false;

        for (int i = 0; i < castDirs.Length; i++)
        {
            Vector3 dir = castDirs[i];
            if (dir.sqrMagnitude < 1e-6f) continue;
            dir.Normalize();

            // Prefer casts into the known wall.
            float preference = Vector3.Dot(dir, stableIntoWall) > 0.5f ? 0f : 0.05f;

            Vector3 origin = tipPos - dir * radius * 0.25f;
            if (!Physics.SphereCast(
                    origin,
                    radius,
                    dir,
                    out RaycastHit hit,
                    surfaceCastDistance,
                    surfaceLayers,
                    QueryTriggerInteraction.Ignore))
                continue;

            if (!IsRoomSurfaceCollider(hit.collider))
                continue;

            float score = hit.distance + preference;
            if (score < bestScore)
            {
                bestScore = score;
                bestHit = hit;
                found = true;
            }
        }

        return found;
    }

    bool IsTipOverlappingRoomSurface(Vector3 tipPos, out Collider overlapped)
    {
        overlapped = null;
        float radius = Mathf.Max(0.004f, surfaceProbeRadius);
        int count = Physics.OverlapSphereNonAlloc(
            tipPos,
            radius,
            _overlapHits,
            surfaceLayers,
            QueryTriggerInteraction.Ignore);

        for (int i = 0; i < count; i++)
        {
            if (!IsRoomSurfaceCollider(_overlapHits[i]))
                continue;
            overlapped = _overlapHits[i];
            return true;
        }

        return false;
    }

    void ApplySurfaceHit(Collider col, Vector3 point, Vector3 normal)
    {
        _lastSurfaceCollider = col;
        _lastContactPoint = point;
        if (normal.sqrMagnitude > 1e-6f)
        {
            Vector3 n = normal.normalized;
            // Keep normal facing toward the tip / room when possible.
            if (Vector3.Dot(n, point - (pencilTip != null ? pencilTip.position : point)) > 0f)
                n = -n;

            _lastSurfaceNormal = n;
            if (surfaceNormalSmoothing > 0f && wasTouchingSurface)
            {
                float t = 1f - Mathf.Exp(-surfaceNormalSmoothing / Mathf.Max(Time.deltaTime, 1e-6f));
                _smoothedSurfaceNormal = Vector3.Slerp(_smoothedSurfaceNormal, n, t).normalized;
            }
            else
            {
                _smoothedSurfaceNormal = n;
            }
        }
    }

    Vector3 GetStableNormal()
    {
        return _smoothedSurfaceNormal.sqrMagnitude > 1e-6f
            ? _smoothedSurfaceNormal.normalized
            : (_lastSurfaceNormal.sqrMagnitude > 1e-6f ? _lastSurfaceNormal.normalized : Vector3.up);
    }

    static Vector3 ProjectOntoPlane(Vector3 point, Vector3 planePoint, Vector3 planeNormal)
    {
        Vector3 n = planeNormal.sqrMagnitude > 1e-6f ? planeNormal.normalized : Vector3.up;
        return point - Vector3.Dot(point - planePoint, n) * n;
    }

    bool IsRoomSurfaceCollider(Collider hit)
    {
        if (hit == null || !hit.enabled)
            return false;

        if (_tipCollider != null && hit == _tipCollider)
            return false;
        if (pencilRoot != null && hit.transform.IsChildOf(pencilRoot))
            return false;
        if (pencilTip != null &&
            (hit.transform == pencilTip || hit.transform.IsChildOf(pencilTip)))
            return false;

        if (hit.GetComponentInParent<MRUKAnchor>() != null)
            return true;

        if (hit is MeshCollider)
            return true;

        return false;
    }

    void StopPinching()
    {
        SetPencilVisible(false);
        EndStroke();
        hasSmoothedRotation = false;
        hasSmoothedPosition = false;
        _hasSmoothedDrawPoint = false;
        wasPinching = false;
        wasTouchingSurface = false;
        middleClearOpenFrames = 0;
        _surfaceLostTimer = 0f;
    }

    float GetPinch(OVRPlugin.HandFinger finger)
    {
        if (_handState.PinchStrength == null ||
            (int)finger >= _handState.PinchStrength.Length)
            return 0f;
        return _handState.PinchStrength[(int)finger];
    }

    bool IsFingerHighConfidence(OVRPlugin.HandFinger finger)
    {
        if (_handState.FingerConfidences == null ||
            (int)finger >= _handState.FingerConfidences.Length)
            return false;
        return _handState.FingerConfidences[(int)finger] == OVRPlugin.TrackingConfidence.High;
    }

    bool TryGetBoneWorldPos(OVRPlugin.BoneId boneId, out Vector3 worldPos)
    {
        worldPos = default;
        int i = (int)boneId;
        if (_handState.BonePositions == null || i < 0 || i >= _handState.BonePositions.Length)
            return false;

        worldPos = TrackingToWorld(_handState.BonePositions[i].FromFlippedZVector3f());
        return true;
    }

    Vector3 TrackingToWorld(Vector3 trackingPos)
    {
        return _trackingSpace != null ? _trackingSpace.TransformPoint(trackingPos) : trackingPos;
    }

    Quaternion ToWorldRotation(OVRPlugin.Quatf q)
    {
        Quaternion local = q.FromFlippedZQuatf();
        return _trackingSpace != null ? _trackingSpace.rotation * local : local;
    }

    void SetPencilVisible(bool visible)
    {
        if (pencilRoot != null)
            pencilRoot.gameObject.SetActive(visible);
    }

    void BeginStroke()
    {
        if (linePrefab == null)
        {
            Debug.LogWarning("[DrawWhileThreePinch] Assign Line Prefab (StrokePrefab).", this);
            return;
        }

        current = Instantiate(linePrefab);
        current.numCapVertices = 12;
        current.numCornerVertices = 12;
        current.useWorldSpace = true;
        current.startWidth = lineWidth;
        current.endWidth = lineWidth;
        points.Clear();
        current.positionCount = 0;
    }

    void AddPoint(Vector3 p)
    {
        if (current == null) return;
        if (points.Count > 0 && Vector3.Distance(points[^1], p) < minDistance) return;
        points.Add(p);
        current.positionCount = points.Count;
        current.SetPosition(points.Count - 1, p);
    }

    void EndStroke()
    {
        if (current == null)
        {
            points.Clear();
            return;
        }

        var finishedPoints = new List<Vector3>(points);
        LineRenderer finishedLine = current;
        Vector3 surfaceNormal = _lastSurfaceNormal;

        current = null;
        points.Clear();

        TrySpawnPortalFromStroke(finishedPoints, surfaceNormal);

        _timedStrokes.Add(new TimedStroke
        {
            line = finishedLine,
            destroyAt = Time.time + strokeLifetimeSeconds
        });
    }

    void TrySpawnPortalFromStroke(List<Vector3> strokePoints, Vector3 surfaceNormal)
    {
        if (circleRecognizer == null)
            return;

        if (!circleRecognizer.IsCircle(
                strokePoints,
                surfaceNormal,
                out Vector3 center,
                out float radius,
                out Vector3 usedNormal))
        {
            if (showDebugLogs)
                Debug.Log($"[DrawWhileThreePinch] Stroke not a circle (points={strokePoints.Count}).", this);
            return;
        }

        GameObject prefab = GetPortalPrefab(activePortalType);
        if (prefab == null)
        {
            Debug.LogWarning(
                $"[DrawWhileThreePinch] No prefab assigned for portal type {activePortalType}.",
                this);
            return;
        }

        Vector3 normal = usedNormal.sqrMagnitude > 1e-6f
            ? usedNormal.normalized
            : (surfaceNormal.sqrMagnitude > 1e-6f ? surfaceNormal.normalized : Vector3.up);

        // Snap center onto the drawing plane / last surface.
        center = SnapCenterToSurface(center, normal);

        // Face into the room (away from wall interior).
        Vector3 up = Vector3.up;
        if (Mathf.Abs(Vector3.Dot(normal, up)) > 0.95f)
            up = Vector3.right;
        Quaternion rotation = Quaternion.LookRotation(-normal, up);
        if (portalEulerOffset != Vector3.zero)
            rotation *= Quaternion.Euler(portalEulerOffset);

        // portalPositionOffset is local to the portal frame, so X/Y/Z mean the same
        // on every wall (right / up / into room after LookRotation + euler).
        Vector3 localOffsetWorld = rotation * portalPositionOffset;
        Vector3 desiredCenter = center + localOffsetWorld + normal * portalSurfaceOffset;
        GameObject portal = Instantiate(prefab, desiredCenter, rotation);

        float circleDiameter = radius * 2f;
        float targetDiameter = Mathf.Max(0.05f, circleDiameter * portalDiameterScale + portalDiameterOffset);

        // Measure diameter at scale 1 from the live instance (handles child meshes /
        // removed children on scene prefab refs), then scale to match the circle.
        portal.transform.localScale = Vector3.one;
        float meshDiameter = GetPortalPlaneDiameter(portal);
        float scale = targetDiameter / Mathf.Max(0.001f, meshDiameter);
        portal.transform.localScale = Vector3.one * scale;

        // Prefab pivot is often not the visual ring center; that offset scales with
        // size and looks like "big portals spawn too high". Re-center after scale.
        AlignPortalVisualCenter(portal, desiredCenter);

        lastCircleCenter = center;
        lastCircleRadius = radius;
        lastCircleDiameter = circleDiameter;
        lastTargetDiameter = targetDiameter;
        lastAppliedScale = scale;
        lastPortalLocalOffsetApplied = portalPositionOffset;
        lastPortalWorldPosition = portal.transform.position;

        if (showDebugLogs)
        {
            Debug.Log(
                $"[DrawWhileThreePinch] Circle → portal {activePortalType} " +
                $"center={center} radius={radius:F3} circleDiameter={circleDiameter:F3} " +
                $"targetDiameter={targetDiameter:F3} scale={scale:F3} localOffset={portalPositionOffset} " +
                $"pivot={portal.transform.position}",
                this);
        }
    }

    Vector3 SnapCenterToSurface(Vector3 center, Vector3 normal)
    {
        if (_lastSurfaceCollider != null)
        {
            Vector3 closest = _lastSurfaceCollider.ClosestPoint(center);
            if ((closest - center).sqrMagnitude > 1e-8f)
                return closest;
        }

        // Project onto last contact plane.
        return center - Vector3.Dot(center - _lastContactPoint, normal) * normal;
    }

    /// <summary>
    /// Diameter of the portal visuals in the portal's local plane (right/up), at current scale.
    /// </summary>
    static float GetPortalPlaneDiameter(GameObject portal)
    {
        if (!TryGetRendererBounds(portal, out Bounds worldBounds))
            return 1f;

        Transform t = portal.transform;
        Vector3 c = worldBounds.center;
        Vector3 e = worldBounds.extents;

        float minR = float.PositiveInfinity, maxR = float.NegativeInfinity;
        float minU = float.PositiveInfinity, maxU = float.NegativeInfinity;

        for (int ix = -1; ix <= 1; ix += 2)
        for (int iy = -1; iy <= 1; iy += 2)
        for (int iz = -1; iz <= 1; iz += 2)
        {
            Vector3 corner = c + new Vector3(e.x * ix, e.y * iy, e.z * iz);
            float r = Vector3.Dot(corner, t.right);
            float u = Vector3.Dot(corner, t.up);
            if (r < minR) minR = r;
            if (r > maxR) maxR = r;
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
        }

        return Mathf.Max(maxR - minR, maxU - minU, 0.001f);
    }

    /// <summary>
    /// Shifts the portal in its local plane so renderer bounds center matches desiredCenter.
    /// Compensates pivot/mesh offsets that grow with scale (without pulling into/out of the wall).
    /// </summary>
    static void AlignPortalVisualCenter(GameObject portal, Vector3 desiredCenter)
    {
        if (!TryGetRendererBounds(portal, out Bounds worldBounds))
            return;

        Vector3 delta = desiredCenter - worldBounds.center;
        Transform t = portal.transform;
        Vector3 planar =
            Vector3.Dot(delta, t.right) * t.right +
            Vector3.Dot(delta, t.up) * t.up;
        portal.transform.position += planar;
    }

    static bool TryGetRendererBounds(GameObject root, out Bounds bounds)
    {
        var renderers = root.GetComponentsInChildren<Renderer>();
        if (renderers == null || renderers.Length == 0)
        {
            bounds = default;
            return false;
        }

        bounds = renderers[0].bounds;
        for (int i = 1; i < renderers.Length; i++)
            bounds.Encapsulate(renderers[i].bounds);
        return true;
    }

    /// <summary>
    /// Maps the selected portal type to a prefab. Extend this when adding more portal kinds.
    /// </summary>
    public GameObject GetPortalPrefab(PortalType type)
    {
        switch (type)
        {
            case PortalType.Speed:
                return speedPortalPrefab;
            default:
                return speedPortalPrefab;
        }
    }

    /// <summary>
    /// Call later from UI to choose which portal the next circle creates.
    /// </summary>
    public void SetActivePortalType(PortalType type)
    {
        activePortalType = type;
    }
}
