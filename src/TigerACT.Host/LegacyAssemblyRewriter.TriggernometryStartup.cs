using Mono.Cecil;
using Mono.Cecil.Cil;

namespace TigerACT.Host;

public static partial class LegacyAssemblyRewriter
{
    private static void BindTriggernometryStartupReads(ModuleDefinition module)
    {
        var plugin = module.GetType("Triggernometry.Core.RealPlugin");
        if (plugin == null) return;

        MethodReference Bridge(string name) => module.ImportReference(typeof(HostPluginBridge).GetMethod(name)!);
        foreach (var method in plugin.Methods.Where(m => m.HasBody && m.Name is
                     "LoadLanguage" or "ReadConfigFile" or "HasConfigurationEndTag" or "GenericExceptionHandler"))
        foreach (var instruction in method.Body.Instructions.ToArray())
        {
            if (instruction.Operand is not MethodReference call) continue;
            switch (method.Name, instruction.OpCode.Code, call.FullName)
            {
                case ("LoadLanguage" or "ReadConfigFile", Code.Call,
                    "System.IO.FileStream System.IO.File::Open(System.String,System.IO.FileMode,System.IO.FileAccess)"):
                    instruction.Operand = Bridge(nameof(HostPluginBridge.OpenTriggernometryInput));
                    break;
                case ("HasConfigurationEndTag", Code.Newobj, "System.Void System.IO.StreamReader::.ctor(System.String)"):
                    instruction.OpCode = OpCodes.Call;
                    instruction.Operand = Bridge(nameof(HostPluginBridge.ReadTriggernometryInput));
                    break;
                case ("GenericExceptionHandler", Code.Call,
                    "System.Windows.Forms.DialogResult System.Windows.Forms.MessageBox::Show(" +
                    "System.Windows.Forms.IWin32Window,System.String,System.String," +
                    "System.Windows.Forms.MessageBoxButtons,System.Windows.Forms.MessageBoxIcon)")
                    when method.Parameters.Count == 2 && method.Parameters[1].ParameterType.FullName == "System.Exception":
                    // Pass the original exception so unrelated notices keep their normal UI.
                    instruction.OpCode = OpCodes.Ldarg;
                    instruction.Operand = method.Parameters[1];
                    var il = method.Body.GetILProcessor();
                    il.InsertAfter(instruction, il.Create(OpCodes.Call, Bridge(nameof(HostPluginBridge.ShowTriggernometryReadError))));
                    break;
            }
        }
    }
}
