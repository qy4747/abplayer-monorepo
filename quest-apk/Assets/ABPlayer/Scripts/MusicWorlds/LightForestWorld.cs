using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// A hundred thousand lamps on hanging strings around the listener. Height is pitch and distance is time,
    /// so the song is a shape that leaves the body and crosses the room.
    /// </summary>
    internal sealed class LightForestWorld : MusicWorld
    {
        const int Columns = 50, Layers = 43, WordsWide = 400, WordsHigh = 100;
        const float Gap = .62f, Rise = .2f;

        static readonly int Old = Shader.PropertyToID("_Old");

        Material air, lamps, words, farewell;
        Mesh shell, forest, plate;

        protected override void Build()
        {
            air = Load("LightForestAir");
            lamps = Load("LightForest");
            words = Load("LightForestWords");
            farewell = Load("LightForestWords");
            farewell.SetFloat(Old, 1);
            var random = new System.Random(7);
            float Next() => (float)random.NextDouble();
            Vector4 Any() => new(Next(), Next(), Next(), Next());
            var turn = Quaternion.Euler(0, 31.7f, 0);
            var stagger = new float[Columns * Columns];
            for (int i = 0; i < stagger.Length; i++) stagger[i] = Next() * Rise;
            var sway = new Vector3[Columns * Columns];
            for (int i = 0; i < sway.Length; i++) sway[i] = new Vector3(Next() - .5f, 0, Next() - .5f) * (Gap * .62f);
            shell = Shell(60);
            forest = Points(Columns * Columns * Layers, i =>
            {
                int x = i % Columns, z = i / Columns % Columns, y = i / (Columns * Columns);
                // Hung by hand, not by ruler. A perfect grid opens empty aisles straight ahead of the listener.
                var spot = turn * new Vector3((x - Columns * .5f + .5f) * Gap, 0, (z - Columns * .5f + .5f) * Gap) + sway[z * Columns + x];
                return (new Vector3(spot.x, -4.2f + y * Rise + stagger[z * Columns + x], spot.z), Any());
            });
            plate = Points(WordsWide * WordsHigh, i =>
                (new Vector3((i % WordsWide + .5f) / WordsWide, (i / WordsWide + .5f) / WordsHigh, 0), Any()));
            Attach("Air", shell, air);
            Attach("Lamps", forest, lamps);
            Attach("Words", plate, words);
            Attach("Words leaving", plate, farewell);
        }

        public override void Tick(in MusicFrame frame, MusicDirector director, float time) { }

        public override void Release()
        {
            base.Release();
            foreach (var item in new Object[] { air, lamps, words, farewell, shell, forest, plate }) Discard(item);
        }
    }
}