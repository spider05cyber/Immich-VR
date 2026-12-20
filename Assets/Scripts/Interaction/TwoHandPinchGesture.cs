using System;
using Oculus.Interaction.Input;
using UnityEngine;

/// <summary>
/// Detects a two-hand pinch-and-spread gesture (hand tracking), like the
/// visionOS zoom: pinch index and thumb on BOTH hands, then pull the hands
/// apart or push them together.
///
/// Events:
/// - Began: both hands have just started pinching.
/// - Updated(delta): change in distance between the two pinch points since
///   Began, in metres. Positive = hands moved apart (spread / zoom in).
/// - Ended(delta): either hand released; final delta.
///
/// Hands are found automatically from the Interaction SDK rig (the
/// [BuildingBlock] OVRComprehensiveInteractionRig in the scene), or can be
/// assigned in the Inspector. Pinch uses hysteresis (on/off thresholds) so a
/// pinch that wobbles near the threshold doesn't flicker on and off.
/// </summary>
public class TwoHandPinchGesture : MonoBehaviour
{
    [Header("Hands (optional — found automatically if left empty)")]
    [SerializeField] private Hand leftHand;
    [SerializeField] private Hand rightHand;

    [Header("Pinch detection")]
    [Tooltip("Index pinch strength needed to START a pinch.")]
    [SerializeField, Range(0.1f, 1f)] private float pinchOnStrength = 0.7f;
    [Tooltip("Index pinch strength below which a pinch is RELEASED.")]
    [SerializeField, Range(0f, 1f)] private float pinchOffStrength = 0.45f;
    [Tooltip("Both pinches must start within this many seconds of each other, so a one-handed pinch that's held while the other hand happens to pinch later doesn't count.")]
    [SerializeField, Min(0.05f)] private float maxStartGapSeconds = 1.5f;

    public event Action Began;
    public event Action<float> Updated;
    public event Action<float> Ended;

    public bool IsActive => _active;

    private bool _leftPinching;
    private bool _rightPinching;
    private float _leftPinchStartTime = -999f;
    private float _rightPinchStartTime = -999f;
    private bool _active;
    private bool _blockedUntilRelease;
    private float _startDistance;
    private float _lastDelta;
    private float _nextFindTime;

    private void OnDisable()
    {
        if (_active)
        {
            _active = false;
            Ended?.Invoke(_lastDelta);
        }

        _leftPinching = _rightPinching = false;
        _blockedUntilRelease = false;
    }

    private void Update()
    {
        FindHandsIfNeeded();

        bool wasLeft = _leftPinching;
        bool wasRight = _rightPinching;
        UpdatePinch(leftHand, ref _leftPinching);
        UpdatePinch(rightHand, ref _rightPinching);

        if (_leftPinching && !wasLeft) _leftPinchStartTime = Time.unscaledTime;
        if (_rightPinching && !wasRight) _rightPinchStartTime = Time.unscaledTime;

        bool both = _leftPinching && _rightPinching;

        if (!both)
        {
            // Releasing EITHER hand clears a block, so you only have to re-pinch that hand.
            _blockedUntilRelease = false;

            if (_active)
            {
                _active = false;
                Ended?.Invoke(_lastDelta);
            }
            return;
        }

        if (!TryGetPinchPoint(leftHand, out Vector3 left) || !TryGetPinchPoint(rightHand, out Vector3 right))
            return;

        float distance = Vector3.Distance(left, right);

        if (!_active)
        {
            if (_blockedUntilRelease)
                return;

            if (Mathf.Abs(_leftPinchStartTime - _rightPinchStartTime) > maxStartGapSeconds)
            {
                // One hand was already holding a pinch (probably grabbing or
                // clicking something) — ignore until a hand lets go.
                _blockedUntilRelease = true;
                return;
            }

            _active = true;
            _startDistance = distance;
            _lastDelta = 0f;
            Began?.Invoke();
            return;
        }

        _lastDelta = distance - _startDistance;
        Updated?.Invoke(_lastDelta);
    }

    private void UpdatePinch(Hand hand, ref bool pinching)
    {
        if (hand == null || !hand.IsTrackedDataValid)
        {
            pinching = false;
            return;
        }

        float strength = hand.GetFingerPinchStrength(HandFinger.Index);
        pinching = pinching ? strength > pinchOffStrength : strength > pinchOnStrength;
    }

    private static bool TryGetPinchPoint(Hand hand, out Vector3 point)
    {
        point = default(Vector3);
        if (hand == null)
            return false;

        if (hand.GetJointPose(HandJointId.HandIndexTip, out Pose index) &&
            hand.GetJointPose(HandJointId.HandThumbTip, out Pose thumb))
        {
            point = (index.position + thumb.position) * 0.5f;
            return true;
        }

        return false;
    }

    // The rig contains several Hand components per side (raw data, filtered,
    // synthetic...). Any of them reports pinch and joint poses; prefer one
    // that is currently tracked, and look again (at most once a second) if
    // the chosen one stops reporting valid data.
    private void FindHandsIfNeeded()
    {
        bool leftOk = leftHand != null && leftHand.isActiveAndEnabled;
        bool rightOk = rightHand != null && rightHand.isActiveAndEnabled;
        if (leftOk && rightOk && leftHand.IsTrackedDataValid && rightHand.IsTrackedDataValid)
            return;

        if (Time.unscaledTime < _nextFindTime)
            return;
        _nextFindTime = Time.unscaledTime + 1f;

        Hand[] hands = FindObjectsByType<Hand>(FindObjectsInactive.Exclude);
        Hand bestLeft = leftOk ? leftHand : null;
        Hand bestRight = rightOk ? rightHand : null;

        foreach (Hand hand in hands)
        {
            if (hand == null)
                continue;

            if (hand.Handedness == Handedness.Left)
            {
                if (bestLeft == null || (!bestLeft.IsTrackedDataValid && hand.IsTrackedDataValid))
                    bestLeft = hand;
            }
            else
            {
                if (bestRight == null || (!bestRight.IsTrackedDataValid && hand.IsTrackedDataValid))
                    bestRight = hand;
            }
        }

        leftHand = bestLeft;
        rightHand = bestRight;
    }
}
