using System.Text.Json;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class RuntimeContinuityChecks
{
    public static void Run(Action<string,Action> test)
    {
        test("R44 old default CPU migrates once while explicit current and custom limits persist",()=>
        {
            var old=new Configuration{SchemaVersion=3};old.Draft.SchemaVersion=3;old.Draft.Resource.CpuRate=3500;
            old.LastEdited=old.Draft.Copy();old.Templates["custom"]=old.Draft.Copy();old.Templates["custom"].Resource.CpuRate=2500;
            ConfigurationCompatibility.Accept(old);
            Assert(old.Draft.Resource.CpuRate==0&&old.LastEdited.Resource.CpuRate==0&&old.Templates["custom"].Resource.CpuRate==2500,"CPU migration changed explicit custom values or kept historical default");
            old.Draft.Resource.CpuRate=3500;
            ConfigurationCompatibility.Accept(old);
            Assert(old.Draft.Resource.CpuRate==3500,"current explicit 35 percent preference was erased");
            Assert(new ResourceSettings().CpuRate==0,"new configuration still defaults to capped CPU");
            var explicitOld=new Configuration{SchemaVersion=2};explicitOld.Draft.SchemaVersion=2;
            explicitOld.Draft.Resource.Mode="custom";explicitOld.Draft.Resource.CpuRate=3500;
            ConfigurationCompatibility.Accept(explicitOld);
            Assert(explicitOld.Draft.Resource.CpuRate==3500,"explicit historical custom 35 percent was erased");
        });
        test("R44 native CPU limit can be enabled changed and disabled without replacing root Job",()=>
        {
            using var job=new Job(@"Local\AL-continuity-"+Guid.NewGuid(),root:true);
            Assert(job.QueryCpuRate() is {Flags:0},"new root still has CPU rate control enabled");
            foreach(var rate in new[]{2500,10000,0})
            {
                job.SetCpuRate(rate);
                Assert(job.QueryCpuRate() is {} actual&&actual.Flags==(rate==0?0u:5u)&&(rate==0||actual.Rate==rate),"CPU update did not reach kernel");
            }
            try{job.SetCpuRate(1);throw new Exception("invalid rate accepted");}catch(ArgumentOutOfRangeException){}
            Assert(job.QueryCpuRate() is {Flags:0},"invalid update mutated root");
        });
        test("R44 new Git policy is unlimited while historical capped Git remains readable",()=>
        {
            var settings=new ResourceSettings();var current=ResourcePolicy.SnapshotFor(settings,0,0);
            Assert(current is {CpuRate:0,GitJobMemoryLimit:0,GitPlanningBytes:0},"new Git or CPU policy remained capped");
            var legacy=current with{CpuRate=3500,GitJobMemoryLimit=ResourcePolicy.GiB,GitPlanningBytes=ResourcePolicy.DefaultGitPlanningBytes};
            var before=JsonSerializer.Serialize(legacy);ResourcePolicy.ValidateSnapshot(legacy,0,0);
            Assert(JsonSerializer.Serialize(legacy)==before,"legacy validation rewrote frozen data");
            foreach(var rate in new[]{0,1500,8000,10000})ResourcePolicy.ValidateSettings(new(){CpuRate=rate},0,0);
            foreach(var rate in new[]{-1,1,1499,10001})
            {
                try{ResourcePolicy.ValidateSettings(new(){CpuRate=rate},0,0);throw new Exception("invalid CPU value accepted");}catch(InvalidDataException){}
            }
        });
    }
    private static void Assert(bool value,string message){if(!value)throw new Exception(message);}
}
