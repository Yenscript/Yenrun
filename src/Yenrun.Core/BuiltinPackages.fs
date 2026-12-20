namespace Yenrun.Core

open System
open System.IO
open System.Reflection
open System.Text

/// Package manifests bundled with the Yenrun host. The AOM implementation lives
/// in Yenrun.Core; these manifests expose its native ABI to Yenscript.
module BuiltinPackages =
    let names = [ "aom"; "aom-auto" ]

    let private resourceName (name: string) = "Yenrun.Core.Packages." + name + ".ysp"

    let tryRead (name: string) : string option =
        if not (List.contains name names) then
            None
        else
            let stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName name)

            match stream with
            | null -> None
            | stream ->
                use reader = new StreamReader(stream, UTF8Encoding(false), true)
                Some(reader.ReadToEnd())
