using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;
using System.Security.Cryptography;
using static Mono.Cecil.Cil.OpCodes;

if (args.Length != 3) throw new ArgumentException("Usage: ReleasePatch <original.dll> <BepInEx directory> <output.dll>");
string expected = Path.GetFileName(args[0]) switch
{
    "PhotoMode.dll" => "B68B5818CC04D9FAB4CF739AEAF87ACEEDB0F2B648A769165F091AE98682F306",
    "KoreanTranslator.dll" => "B1BFEECA973751BF2658488D74E010DCD9E50624A3CF7548264A03E81C9A9B87",
    "TextChat.dll" => "795B372D877C827A766DDD0B3AE876D176EE37E60BFE84BDE6FABF90613189A1",
    _ => throw new ArgumentException("Unknown mod")
};
var bytes = File.ReadAllBytes(args[0]);
if (Convert.ToHexString(SHA256.HashData(bytes)) != expected)
    throw new InvalidDataException("Different release. Review its lifecycle before patching.");
using var asm = AssemblyDefinition.ReadAssembly(new MemoryStream(bytes));
using var unity = AssemblyDefinition.ReadAssembly(Path.Combine(args[1], "interop", "UnityEngine.CoreModule.dll"));
using var harmony = AssemblyDefinition.ReadAssembly(Path.Combine(args[1], "core", "0Harmony.dll"));
var m = asm.MainModule;
TypeDefinition TypeNamed(string name) => m.Types.Single(t => t.Name == name);
MethodDefinition Method(TypeDefinition owner, string name) => owner.Methods.Single(x => x.Name == name);
FieldDefinition Field(TypeDefinition owner, string name) => owner.Fields.Single(x => x.Name == name);
var plugin = TypeNamed("Plugin");
var load = Method(plugin, "Load");
var unload = new MethodDefinition("Unload", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig, m.TypeSystem.Boolean);
plugin.Methods.Add(unload);
var il = unload.Body.GetILProcessor();
var obj = unity.MainModule.GetType("UnityEngine.Object");
var destroy = m.ImportReference(obj.Methods.Single(x => x.Name == "DestroyImmediate" && x.Parameters.Count == 1));
var add = load.Body.Instructions.Single(x => x.Operand is GenericInstanceMethod g && g.Name=="AddComponent");
var component = (TypeDefinition)((GenericInstanceMethod)add.Operand).GenericArguments.Single();
var owned = new FieldDefinition("ReloadComponent",FieldAttributes.Private|FieldAttributes.Static,component);
plugin.Fields.Add(owned);
if (add.Next.OpCode != Pop) throw new InvalidDataException();
add.Next.OpCode = Stsfld;
add.Next.Operand = owned;

void Unpatch(string id)
{
    var h = harmony.MainModule.GetType("HarmonyLib.Harmony");
    il.Emit(Ldstr,id);
    il.Emit(Newobj,m.ImportReference(h.Methods.Single(x=>x.IsConstructor && x.Parameters.Count==1 && x.Parameters[0].ParameterType.FullName=="System.String")));
    il.Emit(Callvirt,m.ImportReference(Method(h,"UnpatchSelf")));
}
void CallStatic(TypeDefinition t,string name)
{
    var target=Method(t,name);
    if(!target.IsStatic || target.HasParameters || target.ReturnType.FullName!="System.Void") throw new InvalidDataException(name);
    if(target.IsPrivate) target.IsAssembly=true;
    il.Emit(Call,target);
}
void StopWorker(string owner,string loopName,string clientName)
{
    var t=TypeNamed(owner);
    var stop=new FieldDefinition("ReloadStopping",FieldAttributes.Assembly|FieldAttributes.Static,m.TypeSystem.Boolean);
    t.Fields.Add(stop);
    var loop=Method(t,loopName);
    loop.Body.SimplifyMacros();
    var code=loop.Body.GetILProcessor();
    // Preserve the original branch target so every iteration checks for cancellation.
    var head=loop.Body.Instructions.First();
    var original=Instruction.Create(Nop);
    original.OpCode=head.OpCode;
    original.Operand=head.Operand;
    head.OpCode=OpCodes.Volatile;
    head.Operand=null;
    var exit=Instruction.Create(Ret);
    var test=Instruction.Create(Ldsfld,stop);
    var proceed=Instruction.Create(Brfalse,original);
    var leaving=Instruction.Create(loop.Body.HasExceptionHandlers ? Leave : Br,exit);
    code.InsertAfter(head,test);
    code.InsertAfter(test,proceed);
    code.InsertAfter(proceed,leaving);
    code.InsertAfter(leaving,original);
    if(loop.Body.HasExceptionHandlers) loop.Body.ExceptionHandlers.Single(x=>x.HandlerType==ExceptionHandlerType.Finally).HandlerEnd=exit;
    code.Append(exit);
    loop.Body.OptimizeMacros();
    il.Emit(Ldc_I4_1);
    il.Emit(OpCodes.Volatile);
    il.Emit(Stsfld,stop);
    var client=Field(t,clientName);
    client.IsAssembly=true;
    var skip=Instruction.Create(Nop);
    il.Emit(Ldsfld,client);
    il.Emit(Brfalse,skip);
    il.Emit(Ldsfld,client);
    il.Emit(Callvirt,new MethodReference("CancelPendingRequests",m.TypeSystem.Void,client.FieldType){HasThis=true});
    il.Append(skip);
}
bool chat=component.Name=="ChatBehaviour";
switch(component.Name)
{
    case "PhotoModeBehaviour":
        var state=TypeNamed("PhotoState");
        foreach(var (flag,action) in new[]{("HudHidden","ShowHud"),("PostFxOff","TogglePostFx"),("FovActive","ResetFov")})
        {
            var skip=Instruction.Create(Nop);
            il.Emit(Ldsfld,Field(state,flag));
            il.Emit(Brfalse,skip);
            CallStatic(state,action);
            il.Append(skip);
        }
        CallStatic(state,"ResetForNewScene");
        break;
    case "ChatBehaviour":
        StopWorker("EmoteLoader","WorkerLoop","client");
        Unpatch("com.gaminggamer.textchat.inputguard");
        break;
    case "TranslatorBehaviour":
        StopWorker("OnlineWorker","Loop","http");
        Unpatch("local.fih.koreantranslator");
        CallStatic(TypeNamed("Glue"),"RestoreAll");
        CallStatic(TypeNamed("Glue"),"ClearCaches");
        var fonts=TypeNamed("KoreanFont");
        var font=Field(fonts,"fontAsset");
        font.IsAssembly=true;
        var init=Method(fonts,"TryInit");
        var getter=init.Body.Instructions.Select(x=>x.Operand).OfType<MethodReference>().First(x=>x.Name=="get_fallbackFontAssets");
        var append=init.Body.Instructions.Select(x=>x.Operand).OfType<MethodReference>().Single(x=>x.Name=="Add" && x.DeclaringType.FullName==getter.ReturnType.FullName);
        var remove=new MethodReference("Remove",m.TypeSystem.Boolean,append.DeclaringType){HasThis=true};
        remove.Parameters.Add(new ParameterDefinition(append.Parameters[0].ParameterType));
        var noFont=Instruction.Create(Nop);
        il.Emit(Ldsfld,font); il.Emit(Brfalse,noFont);
        il.Emit(Call,getter); il.Emit(Brfalse,noFont);
        il.Emit(Call,getter); il.Emit(Ldsfld,font); il.Emit(Callvirt,remove); il.Emit(Pop);
        il.Append(noFont);
        break;
    default: throw new InvalidDataException();
}
var done=Instruction.Create(Nop);
il.Emit(Ldsfld,owned);
il.Emit(Brfalse,done);
if(chat)
{
    var root=Field(component,"root");
    root.IsAssembly=true;
    il.Emit(Ldsfld,owned); il.Emit(Ldfld,root); il.Emit(Call,destroy);
}
il.Emit(Ldsfld,owned);
if(chat) il.Emit(Callvirt,m.ImportReference(Method(unity.MainModule.GetType("UnityEngine.Component"),"get_gameObject")));
il.Emit(Call,destroy);
il.Emit(Ldnull); il.Emit(Stsfld,owned);
il.Append(done);
if(chat){il.Emit(Ldnull);il.Emit(Stsfld,Field(plugin,"Instance"));}
il.Emit(Ldc_I4_1);il.Emit(Ret);
using var output=File.Open(args[2],FileMode.CreateNew,FileAccess.Write);
asm.Write(output);

