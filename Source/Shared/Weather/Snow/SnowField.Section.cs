using System;
using System.Runtime.CompilerServices;

namespace Vostok.Weather.Snow;

public sealed partial class SnowField
{
    // Build the initial accumulation envelope BEFORE accepting the mass budget.
    // Includes hard zeroes (sky blockers, underpasses) introduced after the
    // equilibrium filter. No mass can be clipped by this path during simulation.
    private void SeedEnvelope(int first,int count)
    {
        int end=first+count;
        // Unretained snow does not initialize on near-vertical faces.
        for(int i=first;i<end;i++)
            if(MathF.Abs(Topology.Nodes[i].Slope)>1.55f) SeedColumn(i,0,0,Density[i]);
        for(int i=first+1;i<end;i++) SeedShoulder(i,i-1);
        for(int i=end-2;i>=first;i--) SeedShoulder(i,i+1);
    }

    private void SeedShoulder(int i,int j)
    {
        ref readonly var n=ref Topology.Nodes[i];
        if (!Supported(i) || !Supported(j)) return;
        float cap=Depth(j)+.29f*MathF.Abs(n.X-Topology.Nodes[j].X);
        if(Depth(i)>cap) SeedColumn(i,cap*n.NormalY,cap*n.NormalY,Density[i]);
    }

    // Bed-normal mass is stored per arc width. Mixing the same horizontal
    // strip of the two sections keeps both depth moments and each phase mass.
    // A block is a cache unit only. Every edge is owned by its left node.
    private bool YieldSection(int i, bool body=false)
    {
        bool moved=YieldPair(i,i+1,body,false);
        ref readonly var center=ref Topology.Nodes[i];
        // Exchange mass across the two-cell radius of a broad extremum.
        // On a flat-bottomed trough both immediate gradients can vanish.
        // On locked plastic walls during passive settling, only resolve severe HBack kinks (never FrontDepth/tread grooves).
        if ((body || Density[i]>260f || pressedTread[i]) && center.LocalIndex>=2 && center.LocalIndex+2<Topology.Chains[center.ChainId].NodeCount &&
            Supported(i) && Supported(i-1) && Supported(i+1) && Supported(i-2) && Supported(i+2))
        {
            float h=Depth(i), f=FrontDepth(i,false);
            bool backKink = Kink(.54f*(Depth(i-2)-h),.54f*(Depth(i+2)-h));
            bool locked = !body && (LockedWall(i) || LockedWall(i-1) || LockedWall(i+1));
            if (backKink || (!locked && Kink(.54f*(FrontDepth(i-2,false)-f),.54f*(FrontDepth(i+2,false)-f))))
            {
                moved |= YieldPair(i-2,i,body,true);
                moved |= YieldPair(i,i+2,body,true);
            }
        }
        return moved;
    }

    private bool YieldPair(int i,int j,bool body,bool wide)
    {

        ref readonly var a=ref Topology.Nodes[i];
        ref readonly var b=ref Topology.Nodes[j];
        if(!Supported(i)||!Supported(j)) return false;
        // The last supported pair at an open gate belongs to the spill
        // solver. A reflected blur there would push mass back into the hole.
        if (Topology.Chains[a.ChainId].HasGates &&
            ((a.LocalIndex>0 && !Supported(i-1)) ||
             (b.LocalIndex+1<Topology.Chains[a.ChainId].NodeCount && !Supported(j+1)))) return false;
        float dx=b.X-a.X;
        float bi=Depth(i),bj=Depth(j),ti=TreadDepth(i),tj=TreadDepth(j);
        float db=bi-bj,dt=ti-tj;
        float peak=MathF.Max(MathF.Abs(db),MathF.Abs(dt));
        if(peak<.012f) return false;
        bool lockedPair = !body && (LockedWall(i) || LockedWall(j));
        float baseRepose = Math.Clamp(Config?.Repose ?? SnowMaterial.ReposeTangent, .42f, .62f);
        bool backBend = wide;
        if (!backBend && a.LocalIndex > 0) backBend = Kink(Depth(i - 1) - bi, -db);
        if (!backBend && b.LocalIndex + 1 < Topology.Chains[a.ChainId].NodeCount) backBend = Kink(db, Depth(j + 1) - bj);
        if (lockedPair)
        {
            if (wide)
            {
                if (MathF.Abs(db) <= .020f) return false;
            }
            else if (!backBend)
            {
                int hiLock = db >= 0f ? i : j;
                float lockSlope = MathF.Min(1.52f, SurfaceYieldSlope(CompactionAt(hiLock), Crust[hiLock], baseRepose, snowWetness));
                if (MathF.Abs(db) <= MathF.Max(.035f, lockSlope * dx))
                {
                    // Even on a locked wall, compact down an overhanging >55-deg tread cliff from the high side
                    // without lifting the low tread.
                    if (MathF.Abs(dt) > MathF.Max(.037f, 1.42f * dx))
                    {
                        int k = dt > 0f ? i : j;
                        float limit = HTread[k] - .36f * MathF.Abs(dt) * Topology.Nodes[k].NormalY;
                        if (limit >= 0f && Volume(k, HBack[k], limit) * SnowMaterial.MaxDensity >= Mass(k))
                        {
#if SNOW_RD
                            float oldBk = HBack[k], oldTk = HTread[k];
#endif
                            Store(k, HBack[k], limit, Mass(k), CompactedMass[k], press: true);
#if SNOW_RD
                            SnowMutationTrace.Record(k, SnowMutationSource.Yield, oldBk, HBack[k], oldTk, HTread[k], 0.0);
#endif
                            MarkDirty(k, false, false);
                            for (int s = k - 2; s <= k + 1; s++) EnqueueNextSlump(s, a.ChainId);
                            return true;
                        }
                    }
                    return false;
                }
            }
        }
        bool bend = backBend;
        if (!bend && body && a.LocalIndex > 0)
            bend = Kink(TreadDepth(i - 1) - ti, -dt);
        if (!bend && body && b.LocalIndex + 1 < Topology.Chains[a.ChainId].NodeCount)
            bend = Kink(dt, TreadDepth(j + 1) - tj);
        // Test both ends: at a near-flat trough one adjoining edge can be
        // below the mobility threshold while the other can still yield.
        // The second-neighbour test also applies after a compressed bank
        // has refilled. Its curvature is independent of the remaining rut.
        if(!bend && (body || (!lockedPair && MathF.Abs(db)>.010f && MathF.Max(Density[i],Density[j])>260f)))
            bend=ShoulderBends(i,a.LocalIndex,bi,ti) || ShoulderBends(j,b.LocalIndex,bj,tj);
        int hiNode = db >= 0f ? i : j;
        float cohesiveSlope = body
            ? 1.06f
            : MathF.Min(1.52f, MathF.Max(1.42f, SurfaceYieldSlope(CompactionAt(hiNode), Crust[hiNode], baseRepose, snowWetness)));
        float drive = body ? peak : MathF.Abs(db);
        if(!bend && drive<=MathF.Max(.035f, cohesiveSlope*dx))
        {
            // A newly cut pressure step in a continuous rear bank is compacted
            // down from the high side. Raising the low side kicks the collider.
            if (!body && !wide && MathF.Abs(dt) > .037f && MathF.Abs(db) < .012f)
            {
                int k = dt > 0f ? i : j;
                float limit = HTread[k] - .36f * MathF.Abs(dt) * Topology.Nodes[k].NormalY;
                if (limit >= 0f && Volume(k, HBack[k], limit) * SnowMaterial.MaxDensity >= Mass(k))
                {
#if SNOW_RD
                    float oldBk = HBack[k], oldTk = HTread[k];
#endif
                    Store(k, HBack[k], limit, Mass(k), CompactedMass[k], press: true);
#if SNOW_RD
                    SnowMutationTrace.Record(k, SnowMutationSource.Yield, oldBk, HBack[k], oldTk, HTread[k], 0.0);
#endif
                    MarkDirty(k, false, false);
                    for (int s = k - 2; s <= k + 1; s++) EnqueueNextSlump(s, a.ChainId);
                    return true;
                }
            }
            return false;
        }
        // Also handle pure tread steps on a flat rear bank before horizontal exchange.
        if (!body && !wide && MathF.Abs(dt) > .037f && MathF.Abs(db) < .012f)
        {
            int k = dt > 0f ? i : j;
            float limit = HTread[k] - .36f * MathF.Abs(dt) * Topology.Nodes[k].NormalY;
            if (limit >= 0f && Volume(k, HBack[k], limit) * SnowMaterial.MaxDensity >= Mass(k))
            {
#if SNOW_RD
                float oldBk = HBack[k], oldTk = HTread[k];
#endif
                Store(k, HBack[k], limit, Mass(k), CompactedMass[k], press: true);
#if SNOW_RD
                SnowMutationTrace.Record(k, SnowMutationSource.Yield, oldBk, HBack[k], oldTk, HTread[k], 0.0);
#endif
                MarkDirty(k, false, false);
                for (int s = k - 2; s <= k + 1; s++) EnqueueNextSlump(s, a.ChainId);
                return true;
            }
        }
        float wi=a.NormalY*a.ArcWidth,wj=b.NormalY*b.ArcWidth;
        float exchange=MathF.Min(wi,wj)*(wide?.145f:bend?.22f:.30f);
        // Keep the pressure path one-sided during slow deposition. At
        // subcritical gradients the surface can rest without further mixing,
        // blending smoothly past the 4cm kink onset to avoid a 20x jump in bearing height.
        if (!body && drive <= .055f && MathF.Max(Density[i], Density[j]) <= 260f && !Topology.Chains[a.ChainId].HasGates && !pressedTread[i] && !pressedTread[j])
        {
            float slow = MathF.Min(wi, wj) * .00042f / MathF.Max(1e-5f, drive);
            float ramp = SmoothStep(.040f, .055f, drive);
            exchange = MathF.Min(exchange, slow + (exchange - slow) * ramp);
        }
        if(db>0) exchange=MathF.Min(exchange,wj*(nodeHardCap[j]*b.InvNormalY-bj)/db);
        if(db<0) exchange=MathF.Min(exchange,wi*(nodeHardCap[i]*a.InvNormalY-bi)/-db);
        if(!(exchange>1e-7f)) return false;
        if (!body)
        {
            if (MathF.Abs(db) <= 1e-5f) return false;
            int from = db > 0f ? i : j, to = db > 0f ? j : i;
            ref readonly var nFrom = ref Topology.Nodes[from];
            ref readonly var nTo = ref Topology.Nodes[to];
            float dV = MathF.Abs(db) * exchange;
            float availV = NodeVolume(from);
            float roomV = MathF.Max(0f, (nodeHardCap[to] - EffectivePerpDepth(to)) * nTo.ArcWidth);
            dV = MathF.Min(dV, MathF.Min(availV, roomV));
            if (dV <= 1e-8f) return false;
            double mFrom = Mass(from), mTo = Mass(to);
            double moveM = Math.Min(mFrom, MassShare(from, dV));
            if (moveM <= 1e-12) return false;
            dV = (float)(availV * (moveM / mFrom));
            double moveP = PackedShare(from, moveM);
            double newMFrom = mFrom - moveM, newMTo = mTo + moveM;
            float stainTo = (float)Math.Clamp((Stain[to] * mTo + Stain[from] * moveM) / newMTo, 0.0, 1.0);
            float compTo = (float)Math.Clamp((ActiveCompaction[to] * mTo + ActiveCompaction[from] * moveM) / newMTo, 0.0, 1.0);
            float crustTo = (float)Math.Clamp((Crust[to] * mTo + Crust[from] * moveM) / newMTo, 0.0, 1.0);
            float filmTo = (float)Math.Clamp((MeltFilm[to] * mTo + MeltFilm[from] * moveM) / newMTo, 0.0, 1.0);

            float dhFrom = dV / nFrom.ArcWidth;
            float rawTreadFrom = HTread[from] - dhFrom;
            float treadFrom = MathF.Max(0f, rawTreadFrom);
            float underFrom = treadFrom - rawTreadFrom;
            float backFrom = Math.Clamp(HBack[from] - dhFrom - underFrom, treadFrom, nodeHardCap[from]);

            float dhTo = dV / nTo.ArcWidth;
            float rawBackTo = HBack[to] + dhTo;
            float backTo = MathF.Min(nodeHardCap[to], rawBackTo);
            float overTo = rawBackTo - backTo;
            float treadTo = Math.Clamp(HTread[to] + dhTo + overTo, 0f, backTo);

#if SNOW_RD
            float oldBf = HBack[from], oldTf = HTread[from], oldBt = HBack[to], oldTt = HTread[to];
#endif
            Store(from, backFrom, treadFrom, newMFrom, CompactedMass[from] - moveP);
            Store(to, backTo, treadTo, newMTo, CompactedMass[to] + moveP);
            Stain[to] = stainTo;
            ActiveCompaction[to] = compTo;
            Crust[to] = crustTo;
            MeltFilm[to] = filmTo;
            if (newMFrom <= 0.0) { Stain[from] = ActiveCompaction[from] = Crust[from] = 0f; }
#if SNOW_RD
            SnowMutationTrace.Record(from, SnowMutationSource.Yield, oldBf, HBack[from], oldTf, HTread[from], -moveM);
            SnowMutationTrace.Record(to, SnowMutationSource.Yield, oldBt, HBack[to], oldTt, HTread[to], moveM);
#endif
            MarkDirty(from, false, false);
            MarkDirty(to, false, false);
            for (int k = i - 2; k <= j + 1; k++) EnqueueNextSlump(k, a.ChainId);
            return true;
        }
        float l=exchange/wi,r=exchange/wj;
        double mi=Mass(i),mj=Mass(j),dm=mi*l-mj*r;
        double newMi=mi-dm, newMj=mj+dm;
        double dp=CompactedMass[i]*l-CompactedMass[j]*r;
        double dStain=Stain[i]*mi*l-Stain[j]*mj*r;
        double dComp=ActiveCompaction[i]*mi*l-ActiveCompaction[j]*mj*r;
        double dCrust=Crust[i]*mi*l-Crust[j]*mj*r;
        double dFilm=MeltFilm[i]*mi*l-MeltFilm[j]*mj*r;
        float stainI=newMi>1e-12 ? (float)Math.Clamp((Stain[i]*mi-dStain)/newMi,0,1) : 0f;
        float stainJ=newMj>1e-12 ? (float)Math.Clamp((Stain[j]*mj+dStain)/newMj,0,1) : 0f;
        float compI=newMi>1e-12 ? (float)Math.Clamp((ActiveCompaction[i]*mi-dComp)/newMi,0,1) : 0f;
        float compJ=newMj>1e-12 ? (float)Math.Clamp((ActiveCompaction[j]*mj+dComp)/newMj,0,1) : 0f;
        float crustI=newMi>1e-12 ? (float)Math.Clamp((Crust[i]*mi-dCrust)/newMi,0,1) : 0f;
        float crustJ=newMj>1e-12 ? (float)Math.Clamp((Crust[j]*mj+dCrust)/newMj,0,1) : 0f;
        float filmI=newMi>1e-12 ? (float)Math.Clamp((MeltFilm[i]*mi-dFilm)/newMi,0,1) : 0f;
        float filmJ=newMj>1e-12 ? (float)Math.Clamp((MeltFilm[j]*mj+dFilm)/newMj,0,1) : 0f;
#if SNOW_RD
        float oldBi = HBack[i], oldTi = HTread[i], oldBj = HBack[j], oldTj = HTread[j];
#endif
        Store(i,(bi-db*l)*a.NormalY,(ti-dt*l)*a.NormalY,newMi,CompactedMass[i]-dp);
        Store(j,(bj+db*r)*b.NormalY,(tj+dt*r)*b.NormalY,newMj,CompactedMass[j]+dp);
        Stain[i]=stainI; Stain[j]=stainJ;
        ActiveCompaction[i]=compI; ActiveCompaction[j]=compJ;
        Crust[i]=crustI; Crust[j]=crustJ;
        if(newMi>0) MeltFilm[i]=filmI;
        if(newMj>0) MeltFilm[j]=filmJ;
#if SNOW_RD
        SnowMutationTrace.Record(i, SnowMutationSource.Yield, oldBi, HBack[i], oldTi, HTread[i], -dm);
        SnowMutationTrace.Record(j, SnowMutationSource.Yield, oldBj, HBack[j], oldTj, HTread[j], dm);
#endif
        MarkDirty(i,false,body);
        MarkDirty(j,false,body);
        if(!body)
            for(int k=i-2;k<=j+1;k++) EnqueueNextSlump(k,a.ChainId);
        return true;
    }


    // A wide stamp can vacate several adjacent cells at once. Resolve its
    // shoulders before the next body samples support, including the berm.
    private void RelaxBodySection(in SnowChain ch,int begin,int end)
    {
        int lo=ch.NodeStart+Math.Max(0,begin-6);
        int hi=ch.NodeStart+Math.Min(ch.NodeCount-1,end+6);
        for(int pass=0;pass<16;pass++)
        {
            bool moved=false;
            for(int k=lo;k<hi;k++)
                moved|=YieldSection((pass&1)==0?k:hi-1-(k-lo),true);
            if(!moved) break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Kink(float a,float b) => MathF.Abs(a+b)>.041f ||
        (a*b>0 && MathF.Min(MathF.Abs(a),MathF.Abs(b))>.0145f);

    private bool ShoulderBends(int i,int local,float back,float tread)
    {
        if(local<2 || local+2>=Topology.Chains[Topology.Nodes[i].ChainId].NodeCount ||
           !Supported(i-2) || !Supported(i+2)) return false;
        return Kink((Depth(i-2)-back)*.58f,(Depth(i+2)-back)*.58f) ||
               Kink((TreadDepth(i-2)-tread)*.58f,(TreadDepth(i+2)-tread)*.58f);
    }

    private static float SweepStrain(float x,float travel,float width,float depth,float loose)
    {
        // Integral of a moving pressure pulse. Its hazard is per metre, not per
        // frame. The remaining distance to the sole is the elastic reservoir.
        float q=travel/width * x * depth * loose;
        return 1f-MathF.Exp(-5.4f*q);
    }
}
