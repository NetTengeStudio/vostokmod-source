using System;
using Microsoft.Xna.Framework;

namespace Vostok.Vehicles;

internal struct TruckSnowCoat
{
    private float powder, bonded, melt, wind, rime;
    internal readonly float Rime => rime;
    internal bool Ready { get; private set; }

    internal readonly Vector4 Material => new(powder + bonded, wind, melt, bonded);

    internal void Update(float dt, float speed, float airflow, float sky, float fall, float drift, float frost, float celsius, float humidity)
    {
        if (!(dt > 0) || !float.IsFinite(dt + speed + airflow + sky + fall + drift + frost + celsius + humidity)) return;
        dt = MathF.Min(dt, .1f);
        sky = Math.Clamp(sky, 0, 1);
        frost = Math.Clamp(frost, 0, 1);
        float freeze = Math.Clamp((1.5f - celsius) * .5f, 0, 1);
        float precip = Math.Clamp(fall + drift * .42f, 0, 1.4f) * sky * freeze;
        Ready = true;
        float travel = MathF.Max(0, speed - 2f);
        float blast = MathF.Max(0, MathF.Abs(airflow) - 9f);
        float heat = MathF.Max(0, celsius - .5f);
        wind += (Math.Clamp(airflow / 14f, -1, 1) - wind) * (1 - MathF.Exp(-dt * 1.6f));
        melt += (MathF.Min(1, heat * .11f) - melt) * (1 - MathF.Exp(-dt * .8f));
        float fog = Math.Clamp((humidity - .68f) * 3.125f, 0, 1);
        float deposition = sky * freeze * (.022f * fog * frost + .008f * Math.Clamp(fall, 0, 1));
        rime += (.68f - rime) * (1 - MathF.Exp(-deposition * dt));
        rime *= MathF.Exp(-dt * (.0008f * travel + .04f * heat));
        float caught = .048f * precip / (1 + .03f * travel * travel);
        powder += MathF.Max(0, .92f - powder - bonded) * (1 - MathF.Exp(-caught * dt));
        float set = powder * (1 - MathF.Exp(-(.008f + .015f * frost) * freeze * dt));
        powder = (powder - set) * MathF.Exp(-dt * (.025f * travel + .008f * blast + .044f * heat));
        bonded = (bonded + set) * MathF.Exp(-dt * (.0007f * travel + .00025f * blast + .023f * heat));
    }
}
