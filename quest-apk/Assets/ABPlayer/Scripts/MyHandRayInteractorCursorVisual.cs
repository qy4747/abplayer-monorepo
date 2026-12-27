using Oculus.Interaction;
using UnityEngine;

namespace ABPlayer.Interaction
{
    public class MyHandRayInteractorCursorVisual : MonoBehaviour
    {
        public Object _hand;
        public RayInteractor _rayInteractor;
        public GameObject _cursor;
        public Renderer _renderer;
        public Color _outlineColor, _hoverColor, _selectColor;
        public float _offsetAlongNormal;
        public Transform _playerHead;
        readonly RayCursor visual = new RayCursor();

        void Awake() => visual.Initialize(transform);
        void OnEnable() { if (_rayInteractor) _rayInteractor.WhenPostprocessed += UpdateVisual; }
        void OnDisable() { if (_rayInteractor) _rayInteractor.WhenPostprocessed -= UpdateVisual; if (_renderer) _renderer.enabled = false; }
        void UpdateVisual()
        {
#if ABPLAYER_PICO
            if (PicoGazePinch.ShouldHideCursor(_rayInteractor))
            {
                if (_cursor && _cursor != gameObject && _cursor.activeSelf) _cursor.SetActive(false);
                if (_renderer && _renderer.enabled) _renderer.enabled = false;
                return;
            }
#endif
            visual.Draw(transform, _rayInteractor, _renderer, _cursor, _playerHead,
                _hoverColor, _selectColor, _outlineColor, _offsetAlongNormal, 0.8f);
        }
    }
}
