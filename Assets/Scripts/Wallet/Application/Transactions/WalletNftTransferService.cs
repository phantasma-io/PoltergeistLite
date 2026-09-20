using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using Poltergeist;

namespace Poltergeist.Wallet
{
    /// <summary>
    /// Builds NFT transfer drafts so UI layers stay thin.
    /// </summary>
    public sealed class WalletNftTransferService
    {
        private readonly Func<AccountManager> _accountProvider;
        private readonly WalletNftTransactionBuilder _nftBuilder;
        private readonly WalletFeeRequirement _feeRequirement;

        public WalletNftTransferService(Func<AccountManager> accountProvider, WalletNftTransactionBuilder nftBuilder, WalletFeeRequirement feeRequirement)
        {
            _accountProvider = accountProvider ?? throw new ArgumentNullException(nameof(accountProvider));
            _nftBuilder = nftBuilder ?? throw new ArgumentNullException(nameof(nftBuilder));
            _feeRequirement = feeRequirement ?? throw new ArgumentNullException(nameof(feeRequirement));
        }

        /// <summary>
        /// Builds the transfer as one native Carbon message: a single instance in a Single message,
        /// several in a Multi one. Returns the draft and the price the planner worked out.
        /// </summary>
        /// <remarks>
        /// The planner prices this shape with the chain's own formula, per instance, so the number
        /// shown to the user is what the chain settles. A script cannot be priced that way, because
        /// no formula says what a script will do, and its price has to be budgeted instead.
        /// </remarks>
        private async Task<WalletTransactionDraftResult> BuildScriptlessTransferDraftAsync(string symbol,
            IReadOnlyList<string> ids, Address source, Address destination, AccountManager accountManager)
        {
            try
            {
                if (!_nftBuilder.TryResolveInstances(symbol, ids, accountManager, out var tokenCarbonId, out var instanceIds, out var resolveError))
                {
                    return WalletTransactionDraftResult.Fail(resolveError);
                }

                var to = new Bytes32(destination.GetPublicKey());
                var tx = new TxMsg
                {
                    gasFrom = new Bytes32(source.GetPublicKey()),
                    payload = new SmallString(accountManager.WalletIdentifier)
                };

                if (instanceIds.Length == 1)
                {
                    tx.type = TxTypes.TransferNonFungible_Single;
                    tx.msg = new TxMsgTransferNonFungible_Single
                    {
                        to = to,
                        tokenId = tokenCarbonId,
                        instanceId = instanceIds[0]
                    };
                }
                else
                {
                    tx.type = TxTypes.TransferNonFungible_Multi;
                    tx.msg = new TxMsgTransferNonFungible_Multi
                    {
                        to = to,
                        tokenId = tokenCarbonId,
                        instanceIds = instanceIds
                    };
                }

                var fee = await accountManager.FeeEstimator.EstimateCarbonAsync(tx);
                tx.maxGas = fee.MaxGas;
                tx.maxData = fee.MaxData;

                var description = _nftBuilder.BuildTransferDescription(symbol, destination, ids);
                var plan = WalletTransactionDraft.ForCarbon(description, tx, DomainSettings.RootChainName, fee);
                return WalletTransactionDraftResult.CreateSuccess(plan, ids.Count);
            }
            catch (Exception e)
            {
                return WalletTransactionDraftResult.Fail($"Failed to build NFT transfer transaction.\n{e.Message}");
            }
        }

        public async Task<WalletTransactionDraftResult> BuildNftTransferDraftAsync(string symbol, string destinationAddress, IEnumerable<string> nftIds)
        {
            var accountManager = _accountProvider();
            if (accountManager == null)
            {
                return WalletTransactionDraftResult.Fail("Account manager is not available yet.");
            }

            if (accountManager.CurrentPlatform != PlatformKind.Phantasma)
            {
                return WalletTransactionDraftResult.Fail($"Current platform must be {PlatformKind.Phantasma}");
            }

            var state = accountManager.CurrentState;
            if (state == null)
            {
                return WalletTransactionDraftResult.Fail("Account state is unavailable.");
            }

            Address source;
            Address destination;

            try
            {
                source = Address.Parse(state.address);
            }
            catch
            {
                return WalletTransactionDraftResult.Fail("Invalid source address.");
            }

            try
            {
                destination = Address.Parse(destinationAddress);
            }
            catch
            {
                return WalletTransactionDraftResult.Fail("Invalid destination address.");
            }

            if (source == destination)
            {
                return WalletTransactionDraftResult.Fail("Source and destination address must be different.");
            }

            var ids = nftIds?.Where(x => !string.IsNullOrEmpty(x)).ToList() ?? new List<string>();
            if (ids.Count == 0)
            {
                return WalletTransactionDraftResult.Fail("No NFTs selected for transfer.");
            }

            // The check for fuel happens after the estimate, once the real gas offer is known. See
            // WalletFeeRequirement.DescribeMissingFuel.
            // It matters most here. An NFT transfer split into several transactions offers the sum
            // of all their ceilings, and no fixed threshold could say that number.

            // The wallet sends the transfer as a native message, which the chain prices by its own
            // formula, so the fee is known exactly before anything is signed. The VM script is the
            // other shape the chain accepts, and the user chooses it in the developer settings.
            // Both shapes move the same NFTs.
            if (!accountManager.Settings.useVmTransactions)
            {
                var scriptless = await BuildScriptlessTransferDraftAsync(symbol, ids, source, destination, accountManager);
                if (!scriptless.Success)
                {
                    return scriptless;
                }

                var scriptlessFuelError = _feeRequirement.DescribeMissingFuel(scriptless.Draft.Fee);
                if (scriptlessFuelError != null)
                {
                    return WalletTransactionDraftResult.Fail(scriptlessFuelError);
                }

                return scriptless;
            }

            try
            {
                // Each group becomes its own transaction, so each one is priced against its own
                // size. They do not share a single estimate. The draft then shows the total the
                // user pays across all of them.
                var scripts = new List<byte[]>();
                var fees = new List<WalletFeeEstimate>();
                foreach (var chunk in _nftBuilder.SplitIds(ids))
                {
                    // Each group gets its own budget. Every item transferred adds work units, two
                    // token events and at most one moved lookup row. One more row is added for a
                    // balance row the recipient may not have yet. The flat allowance of a script
                    // therefore has to grow with the size of the group.
                    var (script, fee) = await accountManager.FeeEstimator.BuildScriptWithGasAsync(
                        accountManager.Settings.nexusName,
                        DomainSettings.RootChainName,
                        null,
                        source.GetPublicKey(),
                        (gasPrice, gasLimit) => _nftBuilder.BuildTransferScript(symbol, source, destination, chunk, gasPrice, gasLimit),
                        parameters: WalletFeeEstimator.ForScriptOperations(chunk.Count, (uint)(chunk.Count + 1)));

                    scripts.Add(script);
                    fees.Add(fee);
                }

                var totalFee = WalletFeeEstimate.Aggregate(fees);

                var fuelError = _feeRequirement.DescribeMissingFuel(totalFee);
                if (fuelError != null)
                {
                    return WalletTransactionDraftResult.Fail(fuelError);
                }

                var description = _nftBuilder.BuildTransferDescription(symbol, destination, ids);
                var plan = WalletTransactionDraft.ForScripts(description, scripts, DomainSettings.RootChainName, totalFee, ProofOfWork.None);
                return WalletTransactionDraftResult.CreateSuccess(plan, ids.Count);
            }
            catch (Exception e)
            {
                return WalletTransactionDraftResult.Fail($"Failed to build NFT transfer transaction.\n{e.Message}");
            }
        }

    }
}
