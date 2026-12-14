namespace ElectrumSharp

open System

type BlockchainScriptHashGetBalanceResult =
    {
        Confirmed: Int64
        Unconfirmed: Int64
    }

type BlockchainScriptHashListUnspentResult =
    {
        TxHash: string
        TxPos: int
        Value: Int64
        Height: Int64
    }

type ElectrumClient (jsonRpcClient: JsonRpcTcpClient, timeout: TimeSpan) =

    member self.Logger with set(logger: string -> unit) = jsonRpcClient.Logger <- logger

    member self.BlockchainScriptHashGetBalance (scriptHash: string): Async<BlockchainScriptHashGetBalanceResult> =
        jsonRpcClient.Request<BlockchainScriptHashGetBalanceResult> 
            "blockchain.scripthash.get_balance" 
            [| scriptHash |] 
            timeout

    member self.ServerVersion () : Async<Version> =
        jsonRpcClient.ServerVersion timeout

    member self.BlockchainScriptHashListUnspent (scriptHash: string): Async<array<BlockchainScriptHashListUnspentResult>> =
        jsonRpcClient.Request<array<BlockchainScriptHashListUnspentResult>> 
            "blockchain.scripthash.listunspent" 
            [| scriptHash |] 
            timeout

    member self.BlockchainTransactionGet (txHash: string): Async<string> =
        jsonRpcClient.Request<string> 
            "blockchain.transaction.get" 
            [| txHash |] 
            timeout

    // DON'T DELETE, used in external projects
    member self.BlockchainTransactionIdFromPos (height: uint32) (txPos: uint32): Async<string> =
        jsonRpcClient.Request<string> 
            "blockchain.transaction.id_from_pos" 
            [| height :> obj; txPos :> obj |] 
            timeout

    // NOTE: despite Electrum-X official docs claiming that this method is deprecated... it's not! go read the official
    //       non-shitcoin forked version of the docs: https://electrumx-spesmilo.readthedocs.io/en/latest/protocol-methods.html#blockchain-estimatefee
    member self.BlockchainEstimateFee (numBlocksTarget: int): Async<decimal> =
        jsonRpcClient.Request<decimal> 
            "blockchain.estimatefee" 
            [| numBlocksTarget |] 
            timeout

    member self.BlockchainTransactionBroadcast (txInHex: string): Async<string> =
        jsonRpcClient.Request<string> 
            "blockchain.transaction.broadcast" 
            [| txInHex |] 
            timeout
    
    member self.GetSilentPayments
        (scanPrivateKeyHex: string)
        (spendPublicKeyHex: string)
        (startBlock: int): Async<array<SilentPaymentTransaction>> =
        jsonRpcClient.GetSilentPayments scanPrivateKeyHex spendPublicKeyHex startBlock timeout
