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

type JsonRpcTcpClient
    (
        host: string,
        port: uint32,
        useTls: bool,
        certificateValidator: Option<TlsCertificateValidator>
    ) =

    // plain TCP (no TLS) - kept for backwards compatibility
    new(host: string, port: uint32) = JsonRpcTcpClient(host, port, false, None)

    // TLS with default .NET certificate validation (chain trust + hostname)
    new(host: string, port: uint32, useTls: bool) =
        JsonRpcTcpClient(host, port, useTls, None)

    // TLS with custom certificate validation
    new(host: string, port: uint32, useTls: bool, certificateValidator: TlsCertificateValidator) =
        JsonRpcTcpClient(host, port, useTls, Some certificateValidator)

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

    member self.Request<'TResult> (method: string) (args: array<obj>) (timeout: TimeSpan): Async<'TResult> = async {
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

            rpcClient.StartListening()

            let! response =
                rpcClient.InvokeAsync<'TResult>(method, args) 
                |> Async.AwaitTask
                |> WithTimeout timeout

            rpcClient.Disconnected.RemoveHandler disconnectHandler

            match response with
            | Some value -> return value
            | None -> return raise (CommunticationFailedException "RPC call timed out")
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
