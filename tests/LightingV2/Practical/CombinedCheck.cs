using System;
using System.IO;
using System.Reflection;
internal static class CombinedCheck {
    static int Main(string[] args) {
        string work=Path.GetFullPath(Path.Combine(args[1],".."));Directory.CreateDirectory(work);
        int rc=(int)typeof(PracticalChecks).GetMethod("Main",BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,new object[]{args});
        if(rc!=0)return rc;
        FieldChecks.Run(new[]{Path.Combine(work,"population-atlas.rgba"),work});return 0;
    }
}
