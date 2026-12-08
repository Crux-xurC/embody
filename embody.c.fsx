// embody.c.fsx -- C's seam for embody.fsx: a C function of a shared library called from F# Interactive, one
// row at a time, inside embody.fsx's own call (its time limit, its display and repr). Loaded after
// embody.fsx:
//
//     #load "<embody>/embody.c.fsx";;
//     EmbodyC.setup "<work dir>";;                 // where each row's report and coverage files go
//     Embody.start "<id>" 5000 None;;
//     let xt_<id> = Embody.call (fun () -> EmbodyC.call<int64> "<id>" "<lib.so>" "int64_t (int64_t, int64_t)" "add" [| box 1L; box 2L |]);;
//     Embody.finish "<id>" "<lib>" "add" 2;;
//
// The signature is clang's spelling of the function's type (as Xipe Totec's C scanner gives it). Taken by
// value: the integer types (int8_t … uint64_t, char, short, int, long — 64 bits, LP64 —, long long, size_t
// …), float, double, bool (one byte, as C's, not .NET's four-byte BOOL); void as the return. `'T` is the
// F# type of the return (unit for void), checked against the signature.
//
// Each row loads the library afresh (NativeLibrary.Load … Free): UBSan reports a place once a process, and
// the mark is in the library's data, so a row that hits a place an earlier row hit is reported too; C's
// global variables start over each row too, and the library's constructors run each row. Around the call,
// the hooks of embody.c.hooks.c (linked into the library) when it has them: sanitizer reports to
// <work dir>/<id>.sanitizer.<pid> — a report that let the call go on makes the row an error with its first
// line —, coverage counters reset before and written after to <work dir>/<id>.profraw. A sanitizer that
// ends the process ends the REPL: its report is on standard error too. See ReadMe.full.md, "C through F#
// Interactive (`embody.c.fsx`)".

module EmbodyC

open System
open System.IO
open System.Reflection.Emit
open System.Runtime.InteropServices

/// The version of the protocol with Xipe Totec (setup, call, the hooks): checked before starting.
let protocol = 1

let mutable private workDir = Path.GetTempPath()

/// Where each row's sanitizer report and coverage file are written.
let setup (dir: string) =
    Directory.CreateDirectory dir |> ignore
    workDir <- dir

// --- C types ---------------------------------------------------------------------------------------------

/// A C type taken by value: its F# type, and the type it crosses the boundary as (bool as one byte).
type CType = { Spelling: string; FSharp: Type; Native: Type }

let private types =
    let t name (fs: Type) (native: Type) = name, { Spelling = name; FSharp = fs; Native = native }
    let same name (ty: Type) = t name ty ty
    dict [
        same "int8_t" typeof<sbyte>; same "signed char" typeof<sbyte>; same "char" typeof<sbyte>
        same "uint8_t" typeof<byte>; same "unsigned char" typeof<byte>
        same "int16_t" typeof<int16>; same "short" typeof<int16>
        same "uint16_t" typeof<uint16>; same "unsigned short" typeof<uint16>
        same "int32_t" typeof<int32>; same "int" typeof<int32>
        same "uint32_t" typeof<uint32>; same "unsigned int" typeof<uint32>
        same "int64_t" typeof<int64>; same "long" typeof<int64>; same "long long" typeof<int64>
        same "ssize_t" typeof<int64>; same "ptrdiff_t" typeof<int64>; same "intptr_t" typeof<int64>
        same "uint64_t" typeof<uint64>; same "unsigned long" typeof<uint64>; same "unsigned long long" typeof<uint64>
        same "size_t" typeof<uint64>; same "uintptr_t" typeof<uint64>
        same "float" typeof<float32>; same "double" typeof<float>
        t "bool" typeof<bool> typeof<byte>; t "_Bool" typeof<bool> typeof<byte>
    ]

// "const int", "long int", "unsigned" -> the spelling the table knows
let private normalize (spelling: string) =
    let words =
        spelling.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.filter (fun w -> w <> "const" && w <> "volatile" && w <> "signed" || spelling.Trim() = "signed char")
        |> List.ofArray
    let words =
        match words with
        | [ "unsigned" ] -> [ "unsigned"; "int" ]
        | [] -> [ "int" ]
        | ws when ws.Length > 1 && List.last ws = "int" && List.exists (fun w -> w = "long" || w = "short") ws -> List.take (ws.Length - 1) ws
        | ws -> ws
    if spelling.Trim() = "signed char" then "signed char" else String.Join(" ", words)

/// The C type a spelling names, or why it is not taken.
let ctype (spelling: string) : Result<CType, string> =
    match types.TryGetValue(normalize spelling) with
    | true, ct -> Ok ct
    | _ -> Error(sprintf "the C type %s is not taken (integers, float, double, bool, by value)" (spelling.Trim()))

/// A signature `ret (p1, p2)`: the return (None for void) and the parameters.
let parse (signature: string) : Result<CType option * CType list, string> =
    let s = signature.Trim()
    let opening = s.IndexOf '('
    if opening < 0 || not (s.EndsWith ")") then Error(sprintf "not a function type: %s" s)
    else
        let ret = s.Substring(0, opening).Trim()
        let inner = s.Substring(opening + 1, s.Length - opening - 2).Trim()
        let ps = if inner = "" || inner = "void" then [] else inner.Split(',') |> Array.map (fun p -> p.Trim()) |> List.ofArray
        let ret = if ret = "void" then Ok None else ctype ret |> Result.map Some
        let ps = ps |> List.map ctype
        match ret, List.tryPick (function Error e -> Some e | _ -> None) ps with
        | Error e, _ | _, Some e -> Error e
        | Ok r, None -> Ok(r, ps |> List.map (function Ok c -> c | Error _ -> failwith "unreachable"))

// --- calling ---------------------------------------------------------------------------------------------

// an unmanaged cdecl call through a function pointer (calli): any signature of the types above, no
// delegate type to declare, no marshalling (every type crosses as itself; bool as a byte)
let private invoke (fp: nativeint) (ret: Type) (ps: Type[]) (args: obj[]) : obj =
    let dm = DynamicMethod("xt_c_call", ret, Array.append ps [| typeof<nativeint> |])
    let il = dm.GetILGenerator()
    for i in 0 .. ps.Length - 1 do
        il.Emit(OpCodes.Ldarg, int16 i)
    il.Emit(OpCodes.Ldarg, int16 ps.Length)
    il.EmitCalli(OpCodes.Calli, CallingConvention.Cdecl, ret, ps)
    il.Emit(OpCodes.Ret)
    dm.Invoke(null, Array.append args [| box fp |])

let private hook (lib: nativeint) (name: string) =
    match NativeLibrary.TryGetExport(lib, name) with
    | true, p -> Some p
    | _ -> None

let private withString (s: string) (f: nativeint -> 'a) =
    let p = Marshal.StringToHGlobalAnsi s
    try f p finally Marshal.FreeHGlobal p

let private toNative (ct: CType) (v: obj) : obj =
    let v = if ct.FSharp = typeof<bool> then box (Convert.ToBoolean v) else Convert.ChangeType(v, ct.FSharp, Globalization.CultureInfo.InvariantCulture)
    if ct.FSharp = typeof<bool> then box (if unbox<bool> v then 1uy else 0uy) else v

let private fromNative (ct: CType) (v: obj) : obj =
    if ct.FSharp = typeof<bool> then box (unbox<byte> v <> 0uy) else v

// the first line that says what a sanitizer saw: UBSan's "… runtime error: …", ASan's "ERROR: …"
let private reportLine (text: string) =
    text.Split('\n')
    |> Array.tryFind (fun l -> l.Contains "runtime error:" || l.Contains "ERROR:" || l.Contains "WARNING:")
    |> Option.defaultValue (text.Split('\n').[0])
    |> fun l -> l.Trim()

/// Calls `name` of the library at `lib` with `args`, as the row `id`: the value as `'T` (see the top).
let call<'T> (id: string) (lib: string) (signature: string) (name: string) (args: obj[]) : 'T =
    let ret, ps =
        match parse signature with
        | Ok sg -> sg
        | Error e -> failwith e
    let expected = match ret with None -> typeof<unit> | Some c -> c.FSharp
    if typeof<'T> <> expected then failwithf "%s returns %s, not %s" name expected.Name typeof<'T>.Name
    if args.Length <> ps.Length then failwithf "%s takes %d arguments, given %d" name ps.Length args.Length
    let native = Array.map2 toNative (Array.ofList ps) args
    let reportBase = Path.Combine(workDir, id + ".sanitizer")
    for f in Directory.GetFiles(workDir, id + ".sanitizer.*") do File.Delete f
    let h = NativeLibrary.Load lib
    try
        let fp =
            match hook h name with
            | Some p -> p
            | None -> failwithf "%s has no exported function %s" lib name
        hook h "xt_report_path" |> Option.iter (fun p -> withString reportBase (fun s -> invoke p typeof<Void> [| typeof<nativeint> |] [| box s |] |> ignore))
        hook h "xt_profile_reset" |> Option.iter (fun p -> invoke p typeof<Void> [||] [||] |> ignore)
        let retNative = match ret with None -> typeof<Void> | Some c -> c.Native
        let value = invoke fp retNative (ps |> List.map (fun c -> c.Native) |> Array.ofList) native
        hook h "xt_profile_write" |> Option.iter (fun p -> withString (Path.Combine(workDir, id + ".profraw")) (fun s -> invoke p typeof<int> [| typeof<nativeint> |] [| box s |] |> ignore))
        match Directory.GetFiles(workDir, id + ".sanitizer.*") |> Array.filter (fun f -> FileInfo(f).Length > 0L) with
        | [||] -> ()
        | files -> failwithf "sanitizer: %s (%s)" (reportLine (File.ReadAllText files.[0])) files.[0]
        match ret with
        | None -> unbox<'T> (box ())
        | Some c -> unbox<'T> (fromNative c value)
    finally
        hook h "xt_detach" |> Option.iter (fun p -> invoke p typeof<Void> [||] [||] |> ignore)
        NativeLibrary.Free h
