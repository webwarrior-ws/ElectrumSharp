namespace ElectrumSharp

open System
open System.Net.Sockets
open System.Runtime.Serialization
open System.Text

open Fsdk.FSharpUtil
open StreamJsonRpc

type PascalCaseToSnakeCaseNamingPolicy() = 
    inherit Json.JsonNamingPolicy()

    static let capitalizedWordRegex = RegularExpressions.Regex "[A-Z][a-z0-9]*"

    override self.ConvertName name =
        let evaluator (regexMatch: RegularExpressions.Match) =
            let lowercase = regexMatch.Value.ToLower()
            if regexMatch.Index = 0 then lowercase else "_" + lowercase
        capitalizedWordRegex.Replace(name, Text.RegularExpressions.MatchEvaluator evaluator)

type CommunticationFailedException =
    inherit Exception

    new(message: string, innerException: Exception) = { inherit Exception(message, innerException) }
    new(message: string) = { inherit Exception(message) }
    new() = { inherit Exception() }

type JsonRpcTcpClient
    (
        host: string,
        port: uint32,
        walletName: string
    ) =

    // last version of the protocol [1] as of electrum's source code [2] at the time of
    // writing this... actually this changes relatively rarely (one of the last changes
    // was for 2.4 version [3] (changes documented here[4])
    // [1] https://electrumx-spesmilo.readthedocs.io/en/latest/protocol.html
    // [2] https://github.com/spesmilo/electrum/blob/master/lib/version.py
    // [3] https://github.com/spesmilo/electrum/commit/118052d81597eff3eb636d242eacdd0437dabdd6
    // [4] https://electrumx-spesmilo.readthedocs.io/en/latest/protocol-changes.html
    let PROTOCOL_VERSION_SUPPORTED = Version "1.4"

    static member internal CreateVersion(versionStr: string): Version =
        let correctedVersion =
            if (versionStr.EndsWith("+")) then
                versionStr.Substring(0, versionStr.Length - 1)
            else
                versionStr
        try
            Version(correctedVersion)
        with
        | exn -> raise(Exception("Electrum Server's version disliked by .NET Version class: " + versionStr, exn))

    member __.Host with get() = host

    member val Logger: string -> unit = Console.WriteLine with get, set

    member private self.ConnectAndDo<'TResult> (action: JsonRpc -> Async<'TResult>): Async<'TResult> = async {
        try
            use tcpClient = new TcpClient()
            do! tcpClient.ConnectAsync(host, int port) |> Async.AwaitTask

            let networkStream = tcpClient.GetStream()
            use formatter = new SystemTextJsonFormatter()
            use handler = new NewLineDelimitedMessageHandler(networkStream, networkStream, formatter)
            formatter.JsonSerializerOptions.PropertyNamingPolicy <- PascalCaseToSnakeCaseNamingPolicy()
            use rpcClient = new JsonRpc(handler)

            let disconnectHandler =
                new EventHandler<JsonRpcDisconnectedEventArgs>(
                    fun  _ disconnectedEventArgs ->
                        sprintf "Disconnected (Reason=%A): %s" 
                            disconnectedEventArgs.Reason 
                            disconnectedEventArgs.Description
                        |> self.Logger)
        
            rpcClient.Disconnected.AddHandler disconnectHandler

            rpcClient.StartListening()

            let! result = action rpcClient

            rpcClient.Disconnected.RemoveHandler disconnectHandler

            return result
        with
        | exn ->
            match Fsdk.FSharpUtil.FindException<RemoteRpcException> exn with
            | Some remoteRpcExn -> return raise <| CommunticationFailedException(remoteRpcExn.Message, remoteRpcExn)
            | None -> 
                match Fsdk.FSharpUtil.FindException<SocketException> exn with
                | Some socketExn -> return raise <| CommunticationFailedException(socketExn.Message, socketExn)
                | None -> return raise exn
    }

    member private self.PerformHandshake (rpcClient: JsonRpc) (timeout: TimeSpan) =
        async {
            let! versionResponse =
                rpcClient.InvokeAsync<array<string>>(
                    "server.version" ,
                    // new Electrum servers expect version to be in form of [min, max]
                    [| box walletName; box [| PROTOCOL_VERSION_SUPPORTED.ToString(); PROTOCOL_VERSION_SUPPORTED.ToString() |] |]
                )
                |> Async.AwaitTask
                |> WithTimeout timeout

            match versionResponse with
                | Some value -> return value
                | None -> return raise (CommunticationFailedException "RPC call timed out")
        }

    member self.Request<'TResult> (method: string) (args: array<obj>) (timeout: TimeSpan): Async<'TResult> =
        let performRequerst (rpcClient: JsonRpc) =
            async {
                let! _versionResponse = self.PerformHandshake rpcClient timeout

                let! response =
                    rpcClient.InvokeAsync<'TResult>(method, args) 
                    |> Async.AwaitTask
                    |> WithTimeout timeout

                match response with
                | Some value -> return value
                | None -> return raise (CommunticationFailedException "RPC call timed out")
            }

        self.ConnectAndDo performRequerst

    member self.ServerVersion (timeout: TimeSpan) =
        let getVersion (rpcClient: JsonRpc) =
            async {
                let! response = self.PerformHandshake rpcClient timeout
                return JsonRpcTcpClient.CreateVersion(response.[1])
            }
        self.ConnectAndDo getVersion
