using UnityEngine;
using Oculus.Interaction;

namespace JetXR.VisionUI
{
    public class WindowDepthTransformer : MonoBehaviour, ITransformer
    {
        [SerializeField] private Transform playerHead;
        [SerializeField] private float depthAmplification = 6f;
        [SerializeField] private float minRadius = 0.5f;
        [SerializeField] private float maxRadius = 8f;

        private IGrabbable _grabbable;
        private float _radius;
        private float _previousHandDistanceFromHead;

        public void Initialize(IGrabbable grabbable)
        {
            _grabbable = grabbable;
        }

        public void BeginTransform()
        {
            Pose grabPoint = _grabbable.GrabPoints[0];
            Transform target = _grabbable.Transform;

            _radius = Vector3.Distance(target.position, playerHead.position);
            _previousHandDistanceFromHead = Vector3.Distance(grabPoint.position, playerHead.position);
        }

        public void UpdateTransform()
        {
            Pose grabPoint = _grabbable.GrabPoints[0];
            Transform target = _grabbable.Transform;

            float currentHandDistanceFromHead = Vector3.Distance(grabPoint.position, playerHead.position);
            float handDepthDelta = currentHandDistanceFromHead - _previousHandDistanceFromHead;

            _radius = Mathf.Clamp(_radius + handDepthDelta * depthAmplification, minRadius, maxRadius);
            _previousHandDistanceFromHead = currentHandDistanceFromHead;

            Vector3 direction = (grabPoint.position - playerHead.position).normalized;
            target.position = playerHead.position + direction * _radius;
        }

        public void EndTransform() { }
    }
}