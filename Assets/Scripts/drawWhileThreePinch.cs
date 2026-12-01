using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Draws 3D strokes while holding a three-finger pinch (thumb + index + middle).
/// Uses Meta OVRPlugin with OpenXR/OVR bone-id remapping so the pencil follows
/// those three fingers only — not ring/pinky. Middle-finger occlusion is sticky.
/// </summary>
public class DrawWhileThreePinch : MonoBehaviour
{
    public enum TrackedHand
    {
        Left = OVRPlugin.Hand.HandLeft,
        Right = OVRPlugin.Hand.HandRight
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
    public Vector3 gripLocalOffset = new Vector3(0f, 0f, 0.02f);
    public float pinchInward = 0.005f;

    [Header("Debug")]
    public bool showDebugLogs = true;
    public float statusLogInterval = 2f;

    LineRenderer current;
    readonly List<Vector3> points = new();
    bool wasDrawingMode;
    Quaternion smoothedRotation = Quaternion.identity;
    bool hasSmoothedRotation;
    Vector3 smoothedPosition;
    bool hasSmoothedPosition;
    int middleClearOpenFrames;

    Transform _trackingSpace;
    OVRPlugin.HandState _handState = new OVRPlugin.HandState();
    float _nextStatusLog;
    bool _loggedReady;
    bool _useOpenXRBones;

    // Resolved bone ids for current skeleton version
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
        SetPencilVisible(false);

        Debug.Log(
            $"[DrawWhileThreePinch] Ready. hand={hand}, openXRBones={_useOpenXRBones}, " +
            $"thumbTip={(int)_thumbTipId}, indexTip={(int)_indexTipId}, middleTip={(int)_middleTipId}",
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
                $"middleReliable={middleReliable} drawing={wasDrawingMode}",
                this);
        }

        if (!tracked)
        {
            // Whole hand lost: end stroke.
            if (wasDrawingMode)
                StopDrawing();
            return;
        }

        bool drawingMode = EvaluateDrawingMode(indexPinch, middlePinch, middleReliable);

        if (drawingMode && !wasDrawingMode)
        {
            if (showDebugLogs) Debug.Log("[DrawWhileThreePinch] Start stroke", this);
            SetPencilVisible(true);
            BeginStroke();
            middleClearOpenFrames = 0;
            hasSmoothedRotation = false;
            hasSmoothedPosition = false;
        }
        else if (!drawingMode && wasDrawingMode)
        {
            if (showDebugLogs) Debug.Log("[DrawWhileThreePinch] End stroke", this);
            StopDrawing();
            return;
        }

        wasDrawingMode = drawingMode;
        if (!drawingMode) return;

        if (!TryUpdatePencilFromThreeFingers(middleReliable))
            return;

        Vector3 drawPoint = pencilTip != null ? pencilTip.position :
            (TryGetBoneWorldPos(_indexTipId, out Vector3 tip) ? tip : smoothedPosition);
        AddPoint(drawPoint);
    }

    bool EvaluateDrawingMode(float indexPinch, float middlePinch, bool middleReliable)
    {
        bool thumbIndexStillTogether =
            TryGetBoneWorldPos(_thumbTipId, out Vector3 thumbTip) &&
            TryGetBoneWorldPos(_indexTipId, out Vector3 indexTip) &&
            Vector3.Distance(thumbTip, indexTip) <= thumbIndexReleaseDistance;

        if (!wasDrawingMode)
        {
            // Enter only with a clear three-finger pinch.
            return indexPinch >= pinchEnterThreshold &&
                   middlePinch >= pinchEnterThreshold &&
                   thumbIndexStillTogether;
        }

        // --- Hold logic ---
        // Always require thumb+index to stay close / index still pinching.
        if (!thumbIndexStillTogether || indexPinch < indexHoldThreshold)
        {
            middleClearOpenFrames = 0;
            return false;
        }

        // Middle finger: sticky while occluded / low confidence.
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
            return true; // grace frames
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

        // Grip: centroid of the fingers that form the pencil hold.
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

        // Palm normal from thumb×index only — ring/pinky never contribute.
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

    void StopDrawing()
    {
        SetPencilVisible(false);
        EndStroke();
        hasSmoothedRotation = false;
        hasSmoothedPosition = false;
        wasDrawingMode = false;
        middleClearOpenFrames = 0;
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
        current = null;
        points.Clear();
    }
}
