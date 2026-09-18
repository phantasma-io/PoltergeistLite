using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.Modules;
using PhantasmaPhoenix.VM;
using PhantasmaPhoenix.Unity.Core.Logging;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Builds burn transaction drafts for fungible tokens and NFTs.
    /// </summary>
    public sealed class WalletBurnService
    {
        // The number of new storage blocks a burn writes. The chain measures storage in blocks of
        // 1024 bytes, which it calls quanta, and a row this small takes one block.
        // A burn writes two rows. One counts how much of the token has been burnt. The other is
        // the balance row of the sink, which is the address the chain moves burnt tokens to. Each
        // row is new the first time someone burns this token on this chain.
        // Only a burn sent as a VM script needs this number. The chain prices a script with a flat
        // budget, and that budget cannot see that the script burns anything. A burn sent without a
        // script states nothing, because the planner reads the burn out of the message itself.
        private const uint BurnFungibleScriptStorageQuanta = 2;

        // Returns the two rows above, plus one row for each NFT. Burning an NFT gives the owner
        // back everything it holds. A returned token the owner does not hold yet needs a new
        // balance row.
        private static uint NftBurnScriptStorageQuanta(int instanceCount) => BurnFungibleScriptStorageQuanta + (uint)instanceCount;

        private readonly Func<AccountManager> _accountProvider;
        private readonly WalletNftTransactionBuilder _nftBuilder;
        private readonly WalletFeeRequirement _feeRequirement;

        public WalletBurnService(Func<AccountManager> accountProvider, WalletNftTransactionBuilder nftBuilder, WalletFeeRequirement feeRequirement)
        {
            _accountProvider = accountProvider ?? throw new ArgumentNullException(nameof(accountProvider));
            _nftBuilder = nftBuilder ?? throw new ArgumentNullException(nameof(nftBuilder));
            _feeRequirement = feeRequirement ?? throw new ArgumentNullException(nameof(feeRequirement));
        }

        public async Task<ValidationResult<WalletTransactionDraft>> PrepareFungibleBurnAsync(string symbol, BigInteger availableAmount, BigInteger requestedAmount)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return ValidationResult<WalletTransactionDraft>.Fail("Account manager is not available yet.");
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return ValidationResult<WalletTransactionDraft>.Fail($"Current platform must be {PlatformKind.Phantasma}");
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                return ValidationResult<WalletTransactionDraft>.Fail("Account state is unavailable.");
            }

            if (requestedAmount <= 0 || requestedAmount > availableAmount)
            {
                return ValidationResult<WalletTransactionDraft>.Fail("Invalid burn amount.");
            }

            var draftResult = await BuildFungibleBurnDraftAsync(symbol, requestedAmount, state, accountManager);
            if (!draftResult.Success)
            {
                return ValidationResult<WalletTransactionDraft>.Fail(draftResult.Error);
            }

            // This is checked here and not earlier, because the amount of fuel a burn has to offer
            // is known only once the transaction has been priced.
            var fuelError = _feeRequirement.DescribeMissingFuel(draftResult.Draft.Fee);
            if (fuelError != null)
            {
                return ValidationResult<WalletTransactionDraft>.Fail(fuelError);
            }

            var decimals = Tokens.GetTokenDecimals(symbol, accountManager.CurrentPlatform);
            var message = $"Are you sure you want to burn {WalletAmountFormatter.Format(draftResult.Amount, decimals, accountManager.Settings.balanceDisplayPrecision)} {symbol} tokens?";
            return ValidationResult<WalletTransactionDraft>.Ok(draftResult.Draft, message);
        }

        public Task<WalletTransactionDraftResult> BuildFungibleBurnDraftAsync(string symbol, BigInteger amount)
        {
            var accountManager = _accountProvider();
            var state = accountManager?.CurrentState;
            return BuildFungibleBurnDraftAsync(symbol, amount, state, accountManager);
        }

        private async Task<WalletTransactionDraftResult> BuildFungibleBurnDraftAsync(string symbol, BigInteger amount, AccountState state, AccountManager accountManager)
        {
            if (accountManager == null)
            {
                return WalletTransactionDraftResult.Fail("Account manager is not available yet.");
            }

            if (state == null)
            {
                return WalletTransactionDraftResult.Fail("Account state is unavailable.");
            }

            var balance = state.balances?.FirstOrDefault(x => string.Equals(x.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
            if (balance == null)
            {
                return WalletTransactionDraftResult.Fail($"{symbol} balance is not available.");
            }

            var available = balance.Available;
            var burnAmount = amount;
            if (burnAmount > available && !(accountManager.Settings.devMode && accountManager.Settings.devMode_NoValidation))
            {
                burnAmount = available;
            }

            if (burnAmount <= 0)
            {
                return WalletTransactionDraftResult.Fail($"Not enough {symbol} to burn.");
            }

            var decimals = Tokens.GetTokenDecimals(symbol, accountManager.CurrentPlatform);
            var target = Address.Parse(state.address);

            if (!accountManager.Settings.useVmTransactions)
            {
                return await BuildScriptlessFungibleBurnDraftAsync(symbol, burnAmount, target, accountManager, decimals);
            }

            var (script, fee) = await accountManager.FeeEstimator.BuildScriptWithGasAsync(
                accountManager.Settings.nexusName,
                DomainSettings.RootChainName,
                null,
                target.GetPublicKey(),
                (gasPrice, gasLimit) =>
                {
                    var sb = new ScriptBuilder();
                    sb.AllowGas(target, Address.Null, gasPrice, gasLimit);
                    sb.CallInterop("Runtime.BurnTokens", target, symbol, burnAmount);
                    sb.SpendGas(target);
                    return sb.EndScript();
                },
                parameters: WalletFeeEstimator.ForScriptOperations(1, BurnFungibleScriptStorageQuanta));

            var plan = WalletTransactionDraft.ForSingleScript($"Burn {WalletAmountFormatter.Format(burnAmount, decimals, accountManager.Settings.balanceDisplayPrecision)} {symbol} tokens", script, DomainSettings.RootChainName, fee, ProofOfWork.None);
            return WalletTransactionDraftResult.CreateSuccess(plan, burnAmount);
        }

        private async Task<WalletTransactionDraftResult> BuildScriptlessFungibleBurnDraftAsync(string symbol, BigInteger burnAmount, Address source, AccountManager accountManager, uint decimals)
        {
            try
            {
                var tokenCarbonId = Tokens.GetTokenCarbonId(symbol, accountManager.CurrentPlatform);
                // No expiry is set here. The send path sets it against the expiry window of the
                // chain, at signing time, so it cannot run out while the user reads the draft.
                var tx = new TxMsg
                {
                    type = TxTypes.BurnFungible,
                    gasFrom = new Bytes32(source.GetPublicKey()),
                    payload = new SmallString(accountManager.WalletIdentifier),
                    msg = new TxMsgBurnFungible
                    {
                        tokenId = tokenCarbonId,
                        amount = new IntX(burnAmount)
                    }
                };

                // The wallet states nothing about the chain here. The planner reads the token id
                // out of the message. It counts both rows a burn can write as new, which is the
                // reading that costs more. That covers the first burn of a token. A later burn
                // costs less, and the chain returns the difference.
                var fee = await accountManager.FeeEstimator.EstimateCarbonAsync(tx);
                tx.maxGas = fee.MaxGas;
                tx.maxData = fee.MaxData;

                var description = $"Burn {WalletAmountFormatter.Format(burnAmount, decimals, accountManager.Settings.balanceDisplayPrecision)} {symbol} tokens";
                var plan = WalletTransactionDraft.ForCarbon(description, tx, DomainSettings.RootChainName, fee);
                return WalletTransactionDraftResult.CreateSuccess(plan, burnAmount);
            }
            catch (Exception e)
            {
                return WalletTransactionDraftResult.Fail($"Something went wrong while building transaction.\n{e.Message}");
            }
        }

        public async Task<ValidationResult<WalletTransactionDraft>> PrepareNftBurnAsync(string symbol, IEnumerable<string> nftIds)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return ValidationResult<WalletTransactionDraft>.Fail("Account manager is not available yet.");
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return ValidationResult<WalletTransactionDraft>.Fail($"Current platform must be {PlatformKind.Phantasma}");
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                return ValidationResult<WalletTransactionDraft>.Fail("Account state is unavailable.");
            }

            var ids = nftIds?.Where(x => !string.IsNullOrEmpty(x)).ToList() ?? new List<string>();
            if (ids.Count == 0)
            {
                return ValidationResult<WalletTransactionDraft>.Fail("No NFTs selected.");
            }

            var target = Address.Parse(state.address);
            var message = $"Are you sure you want to burn (destroy) {ids.Count} {symbol} NFTs?";

            if (!accountManager.Settings.useVmTransactions)
            {
                var scriptlessDraft = await BuildScriptlessNftBurnDraftAsync(symbol, ids, target, accountManager);
                if (!scriptlessDraft.Success)
                {
                    Log.WriteWarning($"[Burn] Scriptless NFT burn build failed. symbol={symbol}, count={ids.Count}, ids={string.Join(", ", ids.Take(3))}, error={scriptlessDraft.Error}");
                    return ValidationResult<WalletTransactionDraft>.Fail(scriptlessDraft.Error);
                }

                var scriptlessFuelError = _feeRequirement.DescribeMissingFuel(scriptlessDraft.Draft.Fee);
                if (scriptlessFuelError != null)
                {
                    return ValidationResult<WalletTransactionDraft>.Fail(scriptlessFuelError);
                }

                return ValidationResult<WalletTransactionDraft>.Ok(scriptlessDraft.Draft, message);
            }

            List<byte[]> scripts;
            WalletFeeEstimate fee;
            try
            {
                // Split into groups, the same way NFT transfers are. A burn script also grows with
                // every item, in size, in work units, in events and in the rows it frees. One script
                // without a limit would outgrow the fee estimate made for it.
                scripts = new List<byte[]>();
                var fees = new List<WalletFeeEstimate>();
                foreach (var chunk in _nftBuilder.SplitIds(ids))
                {
                    var (script, chunkFee) = await accountManager.FeeEstimator.BuildScriptWithGasAsync(
                        accountManager.Settings.nexusName,
                        DomainSettings.RootChainName,
                        null,
                        target.GetPublicKey(),
                        (gasPrice, gasLimit) => _nftBuilder.BuildBurnScript(symbol, chunk, target, gasPrice, gasLimit),
                        parameters: WalletFeeEstimator.ForScriptOperations(chunk.Count, NftBurnScriptStorageQuanta(chunk.Count)));
                    scripts.Add(script);
                    fees.Add(chunkFee);
                }

                fee = WalletFeeEstimate.Aggregate(fees);
            }
            catch (Exception e)
            {
                return ValidationResult<WalletTransactionDraft>.Fail($"Failed to build NFT burn transaction.\n{e.Message}");
            }

            var scriptFuelError = _feeRequirement.DescribeMissingFuel(fee);
            if (scriptFuelError != null)
            {
                return ValidationResult<WalletTransactionDraft>.Fail(scriptFuelError);
            }

            var plan = WalletTransactionDraft.ForScripts($"Burn {ids.Count} {symbol} NFTs", scripts, DomainSettings.RootChainName, fee, ProofOfWork.None);
            return ValidationResult<WalletTransactionDraft>.Ok(plan, message);
        }

        private async Task<WalletTransactionDraftResult> BuildScriptlessNftBurnDraftAsync(string symbol, IReadOnlyList<string> ids, Address source, AccountManager accountManager)
        {
            if (ids == null || ids.Count == 0)
            {
                return WalletTransactionDraftResult.Fail("No NFTs selected.");
            }

            try
            {
                var tokenCarbonId = Tokens.GetTokenCarbonId(symbol, accountManager.CurrentPlatform);
                var owner = new Bytes32(source.GetPublicKey());

                if (ids.Count == 1)
                {
                    var tokenData = accountManager.GetNft(symbol, ids[0]);
                    if (string.IsNullOrWhiteSpace(tokenData?.carbonNftAddress))
                    {
                        var errorMessage = MissingCarbonAddressError;
                        Log.WriteWarning($"[Burn] Scriptless NFT burn blocked for {symbol}: {errorMessage} id={ids[0]}, carbonNftAddress={tokenData?.carbonNftAddress ?? "null"}.");
                        return WalletTransactionDraftResult.Fail(errorMessage);
                    }

                    ulong nftTokenCarbonId;
                    ulong instanceId;
                    try
                    {
                        TokenHelperExtensions.UnpackNftAddress(tokenData.carbonNftAddress, out nftTokenCarbonId, out instanceId);
                    }
                    catch (Exception)
                    {
                        var errorMessage = InvalidCarbonAddressError;
                        Log.WriteWarning($"[Burn] Scriptless NFT burn blocked for {symbol}: {errorMessage} id={ids[0]}, carbonNftAddress={tokenData.carbonNftAddress}.");
                        return WalletTransactionDraftResult.Fail(errorMessage);
                    }

                    if (nftTokenCarbonId != tokenCarbonId)
                    {
                        Log.WriteWarning($"[Burn] Scriptless NFT burn token id mismatch for {symbol}: tokens list={tokenCarbonId}, nft data={nftTokenCarbonId}, id={ids[0]}. Using NFT data value.");
                        tokenCarbonId = nftTokenCarbonId;
                    }

                    var tx = new TxMsg
                    {
                        type = TxTypes.BurnNonFungible,
                        gasFrom = owner,
                        payload = new SmallString(accountManager.WalletIdentifier),
                        msg = new TxMsgBurnNonFungible
                        {
                            tokenId = tokenCarbonId,
                            instanceId = instanceId
                        }
                    };

                    // The node prices this burn. Burning an NFT gives the owner back everything
                    // it holds, and the chain charges for each returned asset. The message does
                    // not say what the NFT holds, so that has to be read from the chain.
                    var fee = await accountManager.FeeEstimator.EstimateNftBurnAsync(tx, accountManager.SigningKeys);
                    tx.maxGas = fee.MaxGas;
                    tx.maxData = fee.MaxData;

                    var description = $"Burn {ids.Count} {symbol} NFTs";
                    var plan = WalletTransactionDraft.ForCarbon(description, tx, DomainSettings.RootChainName, fee);
                    return WalletTransactionDraftResult.CreateSuccess(plan);
                }

                var instanceIds = new ulong[ids.Count];
                ulong? selectedTokenCarbonId = null;
                for (var i = 0; i < ids.Count; i++)
                {
                    var tokenData = accountManager.GetNft(symbol, ids[i]);
                    if (string.IsNullOrWhiteSpace(tokenData?.carbonNftAddress))
                    {
                        var errorMessage = MissingCarbonAddressError;
                        Log.WriteWarning($"[Burn] Scriptless NFT burn blocked for {symbol}: {errorMessage} id={ids[i]} (index {i}), carbonNftAddress={tokenData?.carbonNftAddress ?? "null"}.");
                        return WalletTransactionDraftResult.Fail(errorMessage);
                    }

                    ulong nftTokenCarbonId;
                    ulong instanceId;
                    try
                    {
                        TokenHelperExtensions.UnpackNftAddress(tokenData.carbonNftAddress, out nftTokenCarbonId, out instanceId);
                    }
                    catch (Exception)
                    {
                        var errorMessage = InvalidCarbonAddressError;
                        Log.WriteWarning($"[Burn] Scriptless NFT burn blocked for {symbol}: {errorMessage} id={ids[i]} (index {i}), carbonNftAddress={tokenData.carbonNftAddress}.");
                        return WalletTransactionDraftResult.Fail(errorMessage);
                    }

                    if (selectedTokenCarbonId == null)
                    {
                        selectedTokenCarbonId = nftTokenCarbonId;
                    }
                    else if (selectedTokenCarbonId.Value != nftTokenCarbonId)
                    {
                        Log.WriteWarning($"[Burn] Scriptless NFT burn blocked for {symbol}: multiple carbon token ids selected ({selectedTokenCarbonId.Value} vs {nftTokenCarbonId}) at index {i}.");
                        return WalletTransactionDraftResult.Fail("Selected NFTs belong to different Carbon token ids. Please burn them separately.");
                    }

                    instanceIds[i] = instanceId;
                }

                if (selectedTokenCarbonId.HasValue && selectedTokenCarbonId.Value != tokenCarbonId)
                {
                    Log.WriteWarning($"[Burn] Scriptless NFT burn token id mismatch for {symbol}: tokens list={tokenCarbonId}, nft data={selectedTokenCarbonId.Value}. Using NFT data value.");
                    tokenCarbonId = selectedTokenCarbonId.Value;
                }

                var calls = new TxMsgCall[instanceIds.Length];
                for (var i = 0; i < instanceIds.Length; i++)
                {
                    calls[i] = new TxMsgCall
                    {
                        moduleId = (uint)ModuleId.Token,
                        methodId = (uint)TokenContract_Methods.BurnNonFungible,
                        args = BuildBurnNonFungibleCallArgs(tokenCarbonId, owner, new[] { instanceIds[i] })
                    };
                }

                var multiTx = new TxMsg
                {
                    type = TxTypes.Call_Multi,
                    gasFrom = owner,
                    payload = new SmallString(accountManager.WalletIdentifier),
                    msg = new TxMsgCall_Multi
                    {
                        calls = calls
                    }
                };

                // The node prices this batch as well. The planner splits it and prices every burn
                // call with the chain's own formula for a burn, so the batch is not budgeted as a
                // script. Each NFT in the batch is read for what it holds.
                var multiFee = await accountManager.FeeEstimator.EstimateNftBurnAsync(multiTx, accountManager.SigningKeys);
                multiTx.maxGas = multiFee.MaxGas;
                multiTx.maxData = multiFee.MaxData;

                var multiDescription = $"Burn {ids.Count} {symbol} NFTs";
                var multiPlan = WalletTransactionDraft.ForCarbon(multiDescription, multiTx, DomainSettings.RootChainName, multiFee);
                return WalletTransactionDraftResult.CreateSuccess(multiPlan);
            }
            catch (Exception e)
            {
                Log.WriteWarning($"[Burn] Scriptless NFT burn build threw an exception for {symbol} (count={ids?.Count ?? 0}): {e}");
                return WalletTransactionDraftResult.Fail($"Something went wrong while building transaction.\n{e.Message}");
            }
        }

        private static byte[] BuildBurnNonFungibleCallArgs(ulong tokenCarbonId, Bytes32 owner, ulong[] instanceIds)
        {
            using var argsStream = new MemoryStream();
            using var writer = new BinaryWriter(argsStream);
            writer.Write8(tokenCarbonId);
            writer.Write32(owner);
            writer.WriteArray64(instanceIds);
            return argsStream.ToArray();
        }

        private const string MissingCarbonAddressError = "NFT data is missing the Carbon address. Refresh the NFT list and try again.";
        private const string InvalidCarbonAddressError = "NFT Carbon address is invalid. Refresh the NFT list and try again.";


    }
}
