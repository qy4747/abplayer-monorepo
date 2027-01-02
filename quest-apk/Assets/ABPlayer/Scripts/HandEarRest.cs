using UnityEngine;

namespace ABPlayer.Interaction
{
    internal struct HandEarRest
    {
        public bool Blocked { get; private set; }
        float clearSince;

        // A missing wrist cannot prove that the hand has moved away from the ear.
        public void TrackingLost() => clearSince = -1f;

        public bool Sample(Vector3 wrist, float now)
        {
            float margin = Blocked ? .025f : 0f;
            float x = Mathf.Abs(wrist.x);
            if (x >= .055f - margin && x <= .24f + margin &&
                wrist.y >= -.22f - margin && wrist.y <= .12f + margin &&
                wrist.z >= -.26f - margin && wrist.z <= .08f + margin)
            {
                Blocked = true;
                clearSince = -1f;
            }
            else if (Blocked)
            {
                if (clearSince < 0f) clearSince = now;
                if (now - clearSince >= .15f) Blocked = false;
            }
            return Blocked;
        }

#if UNITY_EDITOR
        internal static void Check()
        {
            foreach (float side in new[] { -1f, 1f })
            {
                HandEarRest rest = default;
                Vector3 ear = new(side * .14f, -.09f, -.06f);
                Vector3 front = new(side * .14f, -.09f, .18f);
                if (rest.Sample(front, 0f) || rest.Sample(Vector3.down * .35f, .01f) ||
                    !rest.Sample(ear, .02f) || !rest.Sample(front, .03f) ||
                    !rest.Sample(new Vector3(ear.x, ear.y, .09f), .20f))
                    throw new System.InvalidOperationException("Hand ray ear boundary or hysteresis");
                rest.Sample(front, .21f);
                rest.TrackingLost();
                if (!rest.Sample(front, 1f) || !rest.Sample(front, 1.14f) || rest.Sample(front, 1.16f))
                    throw new System.InvalidOperationException("Hand ray rearmed without a stable wrist");
            }
        }
#endif
    }
}
