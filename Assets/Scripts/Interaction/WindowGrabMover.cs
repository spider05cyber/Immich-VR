using UnityEngine;
using Oculus.Interaction;

namespace JetXR.VisionUI
{
    /// <summary>
    /// Moves a window with the ray from its grab bar, visionOS style: the
    /// window stays on the ray, pushing or pulling the hand moves it further
    /// or nearer, and while it moves it turns and tilts to face your head.
    ///
    /// Rotation is applied to the window's root Canvas, not to the window
    /// itself. The Interaction SDK's PointableCanvasModule works out pointer
    /// hits on the canvas's plane, so a window tilted off that plane would
    /// get clicks in the wrong place. Each window here has its own canvas,
    /// so turning the canvas around the window turns just that window.
    /// </summary>
    public class WindowGrabMover : MonoBehaviour
    {
        [SerializeField] private RayInteractable rayInteractable;
        [SerializeField] private GameObject objectToTransform;
        [SerializeField] private Transform playerHead;
        [SerializeField] private float depthAmplification = 6f;
        [SerializeField] private float minRadius = 0.5f;
        [SerializeField] private float maxRadius = 8f;
        [SerializeField] private Animator animator;

        [Header("Face the head while moving")]
        [Tooltip("Turn the window left/right to face you while it's being moved.")]
        [SerializeField] private bool faceHead = true;
        [Tooltip("Also tilt the window up/down to face you when it's above or below eye level.")]
        [SerializeField] private bool tiltTowardHead = true;
        [Tooltip("Largest up/down tilt, in degrees.")]
        [SerializeField, Range(0f, 89f)] private float maxTiltDegrees = 60f;
        [Tooltip("How quickly the window turns to face you. Higher = snappier, lower = smoother.")]
        [SerializeField, Min(0.1f)] private float turnSmoothing = 10f;

        private RayInteractor currentInteractor;
        private bool isDragging;
        private bool isHovered;
        private float radius;
        private float previousHandDistanceFromHead;

        // Grab point -> window pivot, in the window's own rotation frame, so
        // the grabbed spot stays under the ray while the window turns.
        private Vector3 localCenterOffset;

        // The transform that is actually rotated and moved (the root canvas),
        // and the window's pose relative to it, captured when the grab starts.
        private Transform poseRoot;
        private Vector3 windowPosInRoot;
        private Quaternion windowRotInRoot = Quaternion.identity;
        private bool settling;

        private Transform Window => objectToTransform != null ? objectToTransform.transform : null;

        private void OnEnable()
        {
            if (rayInteractable == null)
                rayInteractable = GetComponent<RayInteractable>();

            rayInteractable.WhenSelectingInteractorViewAdded += HandleSelectingInteractorViewAdded;
            rayInteractable.WhenSelectingInteractorViewRemoved += HandleSelectingInteractorViewRemoved;
            rayInteractable.WhenInteractorViewAdded += HandleHoverEnter;
            rayInteractable.WhenInteractorViewRemoved += HandleHoverExit;

            DrawCanvasAboveHolePunch();
        }

        /// <summary>
        /// The windows' canvases use OVROverlayCanvas in punch-a-hole mode,
        /// and the headset camera also draws them directly (its culling mask
        /// includes their layer). The overlay's "imposter" mesh is tinted
        /// black and clears alpha to punch the hole, and it sits in the same
        /// Transparent queue at the same distance as the canvas, so which of
        /// the two draws last is a tie. While the canvas never moved, that
        /// tie always went the same way. Now that moving a window moves and
        /// turns its canvas, the tie flips, and when the imposter draws
        /// last it erases the window's contents (only additive glows like
        /// the border and grab bar survive). A higher sorting order makes
        /// the canvas always draw after the imposter.
        /// </summary>
        private void DrawCanvasAboveHolePunch()
        {
            if (objectToTransform == null)
                return;

            Canvas canvas = objectToTransform.GetComponentInParent<Canvas>();
            if (canvas == null)
                return;
            canvas = canvas.rootCanvas;

            OVROverlayCanvas overlay = canvas.GetComponent<OVROverlayCanvas>();
            if (overlay == null || !overlay.overlayEnabled ||
                overlay.compositionMode != OVROverlayCanvas.CompositionMode.PunchAHole)
                return;

            if (canvas.sortingOrder < 1)
                canvas.sortingOrder = 1;
        }

        private void OnDisable()
        {
            rayInteractable.WhenSelectingInteractorViewAdded -= HandleSelectingInteractorViewAdded;
            rayInteractable.WhenSelectingInteractorViewRemoved -= HandleSelectingInteractorViewRemoved;
            rayInteractable.WhenInteractorViewAdded -= HandleHoverEnter;
            rayInteractable.WhenInteractorViewRemoved -= HandleHoverExit;
            isDragging = false;
            settling = false;
        }

        private void HandleHoverEnter(IInteractorView view)
        {
            isHovered = true;
            if (animator != null)
                animator.SetTrigger("Highlighted");
        }

        private void HandleHoverExit(IInteractorView view)
        {
            isHovered = false;
            if (animator != null && !isDragging)
                animator.SetTrigger("Normal");
        }

        private void HandleSelectingInteractorViewAdded(IInteractorView view)
        {
            currentInteractor = view as RayInteractor;
            if (currentInteractor == null || objectToTransform == null)
                return;

            if (playerHead == null && Camera.main != null)
                playerHead = Camera.main.transform;
            if (playerHead == null)
                return;

            CapturePoseRoot();

            // Initial radius along the ray: project head -> grab handle onto it.
            Vector3 direction = currentInteractor.Forward.normalized;
            radius = Vector3.Dot(transform.position - playerHead.position, direction);
            radius = Mathf.Clamp(radius, minRadius, maxRadius);

            previousHandDistanceFromHead = Vector3.Distance(currentInteractor.Origin, playerHead.position);

            // Keep the offset between where you grabbed (projected onto the
            // ray) and the window's pivot, so the window doesn't jump.
            Vector3 grabHandleTargetPosition = playerHead.position + direction * radius;
            Vector3 centerOffset = Window.position - grabHandleTargetPosition;
            localCenterOffset = Quaternion.Inverse(Window.rotation) * centerOffset;

            isDragging = true;
            settling = false;

            if (animator != null)
                animator.SetTrigger("Pressed");
        }

        private void HandleSelectingInteractorViewRemoved(IInteractorView view)
        {
            isDragging = false;
            currentInteractor = null;
            // Let the window finish turning toward you after release.
            settling = faceHead;

            if (animator != null)
                animator.SetTrigger(isHovered ? "Highlighted" : "Normal");
        }

        private void Update()
        {
            if (objectToTransform == null || playerHead == null)
                return;

            if (isDragging && currentInteractor != null)
                UpdateDrag();
            else if (settling)
                UpdateSettle();
        }

        private void UpdateDrag()
        {
            float currentHandDistanceFromHead = Vector3.Distance(currentInteractor.Origin, playerHead.position);
            float handDepthDelta = currentHandDistanceFromHead - previousHandDistanceFromHead;

            radius = Mathf.Clamp(radius + handDepthDelta * depthAmplification, minRadius, maxRadius);
            previousHandDistanceFromHead = currentHandDistanceFromHead;

            Vector3 direction = currentInteractor.Forward.normalized;
            Vector3 grabHandleTargetPosition = playerHead.position + direction * radius;

            Quaternion rotation = Window.rotation;
            if (faceHead)
            {
                // Aim from where the window centre is about to be.
                Vector3 centreEstimate = grabHandleTargetPosition + rotation * localCenterOffset;
                rotation = Quaternion.Slerp(rotation, FacingRotation(centreEstimate), SmoothingT());
            }

            Vector3 centre = grabHandleTargetPosition + rotation * localCenterOffset;
            ApplyWindowPose(centre, rotation);
        }

        private void UpdateSettle()
        {
            Vector3 centre = Window.position;
            Quaternion target = FacingRotation(centre);
            Quaternion rotation = Quaternion.Slerp(Window.rotation, target, SmoothingT());

            if (Quaternion.Angle(rotation, target) < 0.25f)
            {
                rotation = target;
                settling = false;
            }

            ApplyWindowPose(centre, rotation);
        }

        private float SmoothingT() => 1f - Mathf.Exp(-turnSmoothing * Time.deltaTime);

        /// <summary>
        /// Rotation that makes a window at 'centre' face the head, with no
        /// roll. Canvases here face +Z away from the viewer, so forward
        /// points from the head to the window.
        /// </summary>
        private Quaternion FacingRotation(Vector3 centre)
        {
            Vector3 toWindow = centre - playerHead.position;
            Vector3 flat = new Vector3(toWindow.x, 0f, toWindow.z);
            if (flat.sqrMagnitude < 1e-6f)
                return Window.rotation; // directly above or below: keep as is

            if (!tiltTowardHead)
                return Quaternion.LookRotation(flat.normalized, Vector3.up);

            float pitch = Mathf.Atan2(toWindow.y, flat.magnitude) * Mathf.Rad2Deg;
            pitch = Mathf.Clamp(pitch, -maxTiltDegrees, maxTiltDegrees);
            Quaternion yaw = Quaternion.LookRotation(flat.normalized, Vector3.up);
            // Positive pitch = window above the head = tilt its face down toward you.
            return yaw * Quaternion.Euler(-pitch, 0f, 0f);
        }

        private void CapturePoseRoot()
        {
            Canvas canvas = objectToTransform.GetComponentInParent<Canvas>();
            poseRoot = canvas != null ? canvas.rootCanvas.transform : Window;

            if (poseRoot == Window)
            {
                windowPosInRoot = Vector3.zero;
                windowRotInRoot = Quaternion.identity;
            }
            else
            {
                windowPosInRoot = poseRoot.InverseTransformPoint(Window.position);       // root's local units
                windowRotInRoot = Quaternion.Inverse(poseRoot.rotation) * Window.rotation;
            }
        }

        /// <summary>
        /// Puts the window at the given world pose by moving and turning its
        /// root canvas, so the window stays on the canvas plane.
        /// </summary>
        private void ApplyWindowPose(Vector3 windowPosition, Quaternion windowRotation)
        {
            if (poseRoot == null)
                CapturePoseRoot();

            if (poseRoot == Window)
            {
                Window.SetPositionAndRotation(windowPosition, windowRotation);
                return;
            }

            Quaternion rootRotation = windowRotation * Quaternion.Inverse(windowRotInRoot);
            Vector3 scaledOffset = Vector3.Scale(poseRoot.lossyScale, windowPosInRoot);
            Vector3 rootPosition = windowPosition - rootRotation * scaledOffset;
            poseRoot.SetPositionAndRotation(rootPosition, rootRotation);
        }
    }
}
