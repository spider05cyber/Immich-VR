using UnityEngine;
using Oculus.Interaction;

namespace JetXR.VisionUI
{
    public class ISDKResizer : MonoBehaviour
    {
        [SerializeField] private RayInteractable rayInteractable;
        [SerializeField] private GameObject objectToTransform;
        [SerializeField] private Animator animator;
        [SerializeField] private string hoveredBool = "RHovered";

        private RayInteractor currentInteractor;
        private Vector3 scaleOnSelectEntered;
        private float distanceOnSelectEntered;
        private bool isDragging;
        private bool isHovered;

        private void OnEnable()
        {
            if (rayInteractable == null)
                rayInteractable = GetComponent<RayInteractable>();

            rayInteractable.WhenSelectingInteractorViewAdded += HandleSelectingInteractorViewAdded;
            rayInteractable.WhenSelectingInteractorViewRemoved += HandleSelectingInteractorViewRemoved;
            rayInteractable.WhenInteractorViewAdded += HandleHoverEnter;
            rayInteractable.WhenInteractorViewRemoved += HandleHoverExit;
        }

        private void OnDisable()
        {
            rayInteractable.WhenSelectingInteractorViewAdded -= HandleSelectingInteractorViewAdded;
            rayInteractable.WhenSelectingInteractorViewRemoved -= HandleSelectingInteractorViewRemoved;
            rayInteractable.WhenInteractorViewAdded -= HandleHoverEnter;
            rayInteractable.WhenInteractorViewRemoved -= HandleHoverExit;
        }

        private void HandleHoverEnter(IInteractorView view)
        {
            isHovered = true;
            if (animator != null)
                animator.SetBool(hoveredBool, true);
        }

        private void HandleHoverExit(IInteractorView view)
        {
            isHovered = false;
            if (!isDragging && animator != null)
                animator.SetBool(hoveredBool, false);
        }

        private void HandleSelectingInteractorViewAdded(IInteractorView view)
        {
            currentInteractor = view as RayInteractor;
            if (currentInteractor == null || objectToTransform == null)
                return;

            scaleOnSelectEntered = objectToTransform.transform.localScale;
            distanceOnSelectEntered = GetPlanarDistance(currentInteractor.Origin);
            isDragging = true;
        }

        private void HandleSelectingInteractorViewRemoved(IInteractorView view)
        {
            isDragging = false;
            currentInteractor = null;

            if (!isHovered && animator != null)
                animator.SetBool(hoveredBool, false);
        }

        private void Update()
        {
            if (!isDragging || currentInteractor == null || objectToTransform == null)
                return;

            float currentDistance = GetPlanarDistance(currentInteractor.Origin);
            objectToTransform.transform.localScale = scaleOnSelectEntered * (currentDistance / distanceOnSelectEntered);
        }

        private float GetPlanarDistance(Vector3 worldPoint)
        {
            Transform windowTransform = objectToTransform.transform;
            Vector3 offset = worldPoint - windowTransform.position;

            float x = Vector3.Dot(offset, windowTransform.right);
            float y = Vector3.Dot(offset, windowTransform.up);

            return Mathf.Sqrt(x * x + y * y);
        }
    }
}