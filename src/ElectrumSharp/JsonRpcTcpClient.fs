namespace ElectrumSharp

open System
open System.IO
open System.Net.Security
open System.Net.Sockets
open System.Runtime.Serialization
open System.Security.Authentication
open System.Security.Cryptography.X509Certificates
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

/// When using TLS, some Electrum servers use self-signed or otherwise
/// non-publicly-trusted certificates, so users can supply their own
/// validation logic here (e.g. certificate pinning by public key/hash).
type TlsCertificateValidator = X509Certificate2 -> bool

type BlockchainSilentpaymentsSubscribeResponse =
    {
        address: string
        labels: array<int>
        start_height: int
    }

type SilentPaymentTransaction =
    {
        height: int
        tx_hash: string
        tweak_key: string
    }

type SilentPaymentProcessor() =
    member val Finished = false with get, set
    member val Transactions = ResizeArray<SilentPaymentTransaction>() with get

    [<JsonRpcMethod("blockchain.silentpayments.subscribe")>]
    member self.ProcessSilentpaymentsSubscribeEvent 
        (_: BlockchainSilentpaymentsSubscribeResponse,
        progress: float,
        history: array<SilentPaymentTransaction>) =
        if progress >= 1.0 then
            self.Finished <- true
        self.Transactions.AddRange history

type JsonRpcTcpClient
    (
        host: string,
        port: uint32,
        walletName: string,
        useTls: bool,
        certificateValidator: Option<TlsCertificateValidator>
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

    // plain TCP (no TLS) - kept for backwards compatibility
    new(host: string, port: uint32, walletName: string) =
        JsonRpcTcpClient(host, port, walletName, false, None)

    // TLS with default .NET certificate validation (chain trust + hostname)
    new(host: string, port: uint32, walletName: string, useTls: bool) =
        JsonRpcTcpClient(host, port, walletName, useTls, None)

    // TLS with custom certificate validation
    new(host: string, port: uint32, walletName: string, useTls: bool, certificateValidator: TlsCertificateValidator) =
        JsonRpcTcpClient(host, port, walletName, useTls, Some certificateValidator)

    member __.Host with get() = host

    member val Logger: string -> unit = Console.WriteLine with get, set

    member private self.EstablishStream(tcpClient: TcpClient): Async<Stream> =
        let plainStream = tcpClient.GetStream()

        if not useTls then
            async { return plainStream :> Stream }
        else
            async {
                let sslStream =
                    new SslStream(
                        plainStream,
                        leaveInnerStreamOpen = false,
                        userCertificateValidationCallback =
                            match certificateValidator with
                            | Some validator ->
                                RemoteCertificateValidationCallback(
                                    fun _ certificate _ _ -> validator (certificate :?> X509Certificate2))
                            | None ->
                                // null callback => SslStream's default validation
                                // (chain trust + hostname match against `host`)
                                null
                    )

                try
                    do!
                        sslStream.AuthenticateAsClientAsync(host)
                        |> Async.AwaitTask
                    return sslStream :> Stream
                with
                | exn ->
                    (sslStream :> IDisposable).Dispose()
                    return raise exn
            }

    member private self.ConnectAndDo<'TResult> (action: JsonRpc -> Async<'TResult>) (timeout: TimeSpan): Async<'TResult> = async {
        try
            use tcpClient = new TcpClient()
            do! tcpClient.ConnectAsync(host, int port) |> Async.AwaitTask

            use! stream = self.EstablishStream tcpClient

            use formatter = new SystemTextJsonFormatter()
            use handler = new NewLineDelimitedMessageHandler(stream, stream, formatter)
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
                | None ->
                    match Fsdk.FSharpUtil.FindException<AuthenticationException> exn with
                    | Some authExn ->
                        return raise <| CommunticationFailedException(authExn.Message, authExn)
                    | None -> return raise exn
    }

    member private self.PerformHandshake (rpcClient: JsonRpc) (timeout: TimeSpan) =
        async {
            // This call is here because AddLocalRpcTarget or similar calls on rpcClient must occur before it.
            rpcClient.StartListening()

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

        self.ConnectAndDo performRequerst timeout

    member self.ServerVersion (timeout: TimeSpan) =
        let getVersion (rpcClient: JsonRpc) =
            async {
                let! response = self.PerformHandshake rpcClient timeout
                return JsonRpcTcpClient.CreateVersion(response.[1])
            }
        self.ConnectAndDo getVersion timeout

    member self.GetSilentPayments
        (scanPrivateKeyHex: string)
        (spendPublicKeyHex: string)
        (startBlock: int)
        (timeout: TimeSpan) =
        let receiveSilentPayments (rpcClient: JsonRpc) =
            async {
                let silentPaymentsProcessor = SilentPaymentProcessor()
                rpcClient.AddLocalRpcTarget silentPaymentsProcessor

                let! _versionResponse = self.PerformHandshake rpcClient timeout

                let subscribeArgs = [| box scanPrivateKeyHex; box spendPublicKeyHex; box startBlock |]
                let! subscribeResponse =
                    rpcClient.InvokeAsync<BlockchainSilentpaymentsSubscribeResponse>("blockchain.silentpayments.subscribe", subscribeArgs) 
                    |> Async.AwaitTask
                    |> WithTimeout timeout

                match subscribeResponse with
                | None -> return raise (CommunticationFailedException "blockchain.silentpayments.subscribe call timed out")
                | Some _response ->
                    let start = System.DateTime.Now
                    while not silentPaymentsProcessor.Finished do
                        do! Async.Sleep (TimeSpan.FromSeconds 0.1)
                        if System.DateTime.Now - start > timeout then
                            return raise (CommunticationFailedException "Waiting for silent payments history timed out")

                    return silentPaymentsProcessor.Transactions.ToArray()
            }

        self.ConnectAndDo receiveSilentPayments timeout
