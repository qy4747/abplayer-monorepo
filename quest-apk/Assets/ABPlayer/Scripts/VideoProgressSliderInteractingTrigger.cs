using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    public class VideoProgressSliderInteractingTrigger : UnityEngine.MonoBehaviour,
        UnityEngine.EventSystems.IPointerDownHandler,
        UnityEngine.EventSystems.IPointerUpHandler,
        UnityEngine.EventSystems.IBeginDragHandler,
        UnityEngine.EventSystems.IEndDragHandler
    {
        public VideoProgressController videoProgressController;

        private void Awake()
        {
            if (videoProgressController == null)
            {
                videoProgressController = GetComponentInParent<VideoProgressController>();
            }
        }

        public void OnPointerDown(UnityEngine.EventSystems.PointerEventData eventData)
        {
            if (videoProgressController != null) videoProgressController.OnSliderBeginInteract();
        }

        public void OnBeginDrag(UnityEngine.EventSystems.PointerEventData eventData)
        {
            if (videoProgressController != null) videoProgressController.OnSliderBeginInteract();
        }

        public void OnEndDrag(UnityEngine.EventSystems.PointerEventData eventData)
        {
            if (videoProgressController != null) videoProgressController.OnSliderEndInteract();
        }

        public void OnPointerUp(UnityEngine.EventSystems.PointerEventData eventData)
        {
            if (eventData != null && Interaction.CommonData.IsRestingPointer(eventData.pointerId))
            {
                if (videoProgressController) videoProgressController.CancelSliderInteraction();
                return;
            }
            if (videoProgressController != null) videoProgressController.OnSliderEndInteract();
        }
    }
}
