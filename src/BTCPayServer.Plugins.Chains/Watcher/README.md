# Chain layer from the watcher

These files began as a copy of [neo-payment-watcher](https://github.com/Salardx/neo-payment-watcher) (`src/NeoPaymentWatcher/Chains` and `Neo`), and they keep its namespaces. They are the watch-only core: JSON-RPC over several endpoints with failover, Neo N3 block and application-log parsing, EVM block, receipt and log parsing by block hash, address checks (Base58, and EIP-55 with an in-house Keccak-256), amount maths and payment links.

They are no longer a copy. The plugins have changed most of them since, and they are maintained here: the two repositories are not kept in step, and a change in one is carried to the other by hand where it applies. Among the differences:

- `ChainProfile.cs` keeps only the record (BTCPay Server supplies the chain parameters, so the watcher's preset resolver is not needed) and knows two more kinds of chain, `near` and `solana`. `TokenRegistry.cs` is reduced to its constants, and `Base58.cs` was split out of `NeoAddress.cs` here.
- `JsonRpcClient.cs` names `HttpClientJsonExtensions.PostAsJsonAsync` explicitly, because BTCPay Server ships an extension method with the same name in `System.Net.Http`. It also takes named parameters (an object instead of an array), reads a JSON-RPC error that arrives on a non-2xx status and keeps NEAR's error `name` and `cause` on `JsonRpcException`, sends several calls in one request, and can put a check to each endpoint before anything else is asked of it.
- `NeoChainClient.cs` and `EvmChainClient.cs` use that check to ask every node which network it is on; they tell the time of a block and can be turned to their next node (`IChainClient.GetBlockTimeAsync` and `UseAnotherNode`).

The NEAR and Solana clients live outside this folder, in `../Near/` and `../Solana/`.
