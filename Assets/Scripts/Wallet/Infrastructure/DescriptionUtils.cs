using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.Core.Extensions;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.Modules;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.Vm;
using PhantasmaPhoenix.Unity.Core.Logging;
using PhantasmaPhoenix.VM;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using PhantasmaPhoenix.Unity.Core;
using Poltergeist.Wallet;
using VmValue = PhantasmaPhoenix.Protocol.VmValue;

namespace Poltergeist
{

    // This class is static on purpose. Every member of it is static, and nobody ever attached it
    // to a GameObject. It used to inherit MonoBehaviour, so it could be added to a scene by mistake.
    public static class DescriptionUtils
    {
        private static bool CheckIfCallShouldBeIgnored(DisasmMethodCall call)
        {
            return ("gas".Equals(call.ContractName) && (call.MethodName == "AllowGas" || call.MethodName == "SpendGas"));
        }

        private static string GetCallFullName(DisasmMethodCall call)
        {
            if (!string.IsNullOrEmpty(call.ContractName))
                return $"{call.ContractName}.{call.MethodName}";
            else
                return call.MethodName;
        }

        private static bool CompareCalls(DisasmMethodCall call1, DisasmMethodCall call2, params int[] argNumbersToCompare)
        {
            // Compare contract and method names.
            if (GetCallFullName(call1) != GetCallFullName(call2))
                return false;

            for (int i = 0; i < argNumbersToCompare.Length; i++)
            {
                // Compare all arguments as strings.
                if (call1.Arguments[argNumbersToCompare[i]].AsString() != call2.Arguments[argNumbersToCompare[i]].AsString())
                    return false;
            }

            return true;
        }

        private static string GetStringArg(DisasmMethodCall call, int argumentNumber)
        {
            try
            {
                return call.Arguments[argumentNumber].AsString();
            }
            catch (Exception e)
            {
                throw new Exception($"{GetCallFullName(call)}: Error: Cannot get description for argument #{argumentNumber + 1} [String]: {e.Message}");
            }
        }

        private static BigInteger GetNumberArg(DisasmMethodCall call, int argumentNumber)
        {
            try
            {
                return call.Arguments[argumentNumber].AsNumber();
            }
            catch (Exception e)
            {
                throw new Exception($"{GetCallFullName(call)}: Error: Cannot get description for argument #{argumentNumber + 1} [Number]: {e.Message}");
            }
        }

        private static Timestamp GetTimestampArg(DisasmMethodCall call, int argumentNumber)
        {
            try
            {
                return call.Arguments[argumentNumber].AsTimestamp();
            }
            catch (Exception e)
            {
                throw new Exception($"{GetCallFullName(call)}: Error: Cannot get description for argument #{argumentNumber + 1} [Timestamp]: {e.Message}");
            }
        }

        private static byte[] GetByteArrayArg(DisasmMethodCall call, int argumentNumber)
        {
            try
            {
                return call.Arguments[argumentNumber].AsByteArray();
            }
            catch (Exception e)
            {
                throw new Exception($"{GetCallFullName(call)}: Error: Cannot get description for argument #{argumentNumber + 1} [String]: {e.Message}");
            }
        }

        private static List<string> knownContracts = null;
        private static Dictionary<string, int> methodTable = DisasmUtils.GetDefaultDisasmTable();


        public static void RegisterContractMethod(string contractMethod, int paramCount)
        {
            methodTable[contractMethod] = paramCount;
        }

        private static async Task LoadContractMethodsAsync(string contract, AccountManager accountManager, CancellationToken cancellationToken)
        {
            try
            {
                var contractStruct = await AsyncPhantasma.FromApi(
                    (Action<PhantasmaPhoenix.RPC.Models.ContractResult> onSuccess, Action<EPHANTASMA_SDK_ERROR_TYPE, string> onError) =>
                        accountManager.phantasmaApi.GetContract(
                            contract,
                            onSuccess,
                            onError,
                            timeout: WebClient.DefaultTimeout,
                            retries: NetworkRetryPolicy.Retries),
                    cancellationToken);

                Log.Write($"Registering {contractStruct.Methods.Length} methods for {contract}");

                foreach (var method in contractStruct.Methods)
                {
                    Log.Write($"Registering contract method {contract}.{method.Name} with {method.Parameters.Length} parameters");
                    RegisterContractMethod($"{contract}.{method.Name}", method.Parameters.Length);
                }
            }
            catch (PhantasmaRequestException)
            {
                Log.WriteWarning("Could not fetch contract info: " + contract);
            }
        }

        private static string ShortenTokenId(string tokenId)
        {
            if (String.IsNullOrEmpty(tokenId) || tokenId.Length <= 13)
                return tokenId;

            return tokenId.Substring(0, 5) + "..." + tokenId.Substring(tokenId.Length - 5);
        }

        private static string ShortenAddress(string address)
        {
            // Full address on desktop where there is room; shorten only on small mobile screens.
            if (!Application.isMobilePlatform || String.IsNullOrEmpty(address) || address.Length <= 15)
                return address;

            return address.Substring(0, 6) + "..." + address.Substring(address.Length - 6);
        }

        public static async Task<(string Description, string Error)> GetDescriptionAsync(byte[] script, bool devMode, CancellationToken cancellationToken = default)
        {
            if (knownContracts == null)
            {
                // Collecting known contract names
                knownContracts = methodTable.Keys.Select(x => x.IndexOf(".") > 0 ? x.Substring(0, x.IndexOf(".")) : x).Distinct().ToList();
            }

            var accountManager = AccountManager.Instance;

            IEnumerable<string> contracts;

            try
            {
                contracts = DisasmUtils.ExtractContractNames(script).Where(x => !knownContracts.Contains(x));
            }
            catch (Exception e)
            {
                return (null, e.ToString());
            }

            var contractLoadTasks = contracts.Select(contract => LoadContractMethodsAsync(contract, accountManager, cancellationToken)).ToArray();
            await Task.WhenAll(contractLoadTasks);

            IEnumerable<DisasmMethodCall> disasm;
            try
            {
                disasm = DisasmUtils.ExtractMethodCalls(script, methodTable);
            }
            catch (Exception e)
            {
                return (null, e.ToString());
            }

            // Checking if all calls are "market.SellToken" calls only or "Runtime.TransferToken" only,
            // and we can group them.
            int groupSize = 0;
            DisasmMethodCall? prevCall = null;
            foreach (var call in disasm)
            {
                if (CheckIfCallShouldBeIgnored(call) && !devMode)
                {
                    continue;
                }

                if (GetCallFullName(call) == "Runtime.TransferToken")
                {
                    if (prevCall != null && !CompareCalls((DisasmMethodCall)prevCall, call, 0, 1))
                    {
                        groupSize = 0;
                        break;
                    }

                    groupSize++;
                }
                else if (GetCallFullName(call) == "market.SellToken")
                {
                    if (prevCall != null && !CompareCalls((DisasmMethodCall)prevCall, call, 0, 2, 4, 5))
                    {
                        groupSize = 0;
                        break;
                    }

                    groupSize++;
                }
                else
                {
                    // Different call, grouping is not supported.
                    groupSize = 0;
                    break;
                }

                prevCall = call;
            }

            int transferTokenCounter = 0; // Counting "market.TransferToken" calls, needed for grouping.
            int sellTokenCounter = 0; // Counting "market.SellToken" calls, needed for grouping.

            var sb = new StringBuilder();
            foreach (var entry in disasm)
            {
                if (CheckIfCallShouldBeIgnored(entry) && !devMode)
                {
                    continue;
                }

                // Put it to log so that developer can easily check what PG is receiving.
                var unprocessedMethodCall = "Unprocessed method call: " + entry.ToString();
                Log.Write(unprocessedMethodCall);
                if (devMode)
                {
                    sb.AppendLine(unprocessedMethodCall);
                    sb.AppendLine();
                }

                switch (GetCallFullName(entry))
                {
                    case "gas.AllowGas":
                        {
                            string from, to;
                            if (entry.Arguments[0].Type.ToString() == "Bytes")
                            {
                                from = Serialization.Unserialize(GetByteArrayArg(entry, 0), typeof(Address)).ToString();
                            }
                            else
                            {
                                from = GetStringArg(entry, 0);
                            }
                            if (entry.Arguments[1].Type.ToString() == "Bytes")
                            {
                                to = Serialization.Unserialize(GetByteArrayArg(entry, 1), typeof(Address)).ToString();
                            }
                            else
                            {
                                to = GetStringArg(entry, 1);
                            }
                            var gasPrice = GetNumberArg(entry, 2);
                            var gasLimit = GetNumberArg(entry, 3);

                            sb.AppendLine($"\u2605 AllowGas price: {gasPrice} limit: {gasLimit} from {ShortenAddress(from)} to {ShortenAddress(to)}.");

                            break;
                        }

                    case "gas.SpendGas":
                        {
                            string address;
                            if (entry.Arguments[0].Type.ToString() == "Bytes")
                            {
                                address = Serialization.Unserialize(GetByteArrayArg(entry, 0), typeof(Address)).ToString();
                            }
                            else
                            {
                                address = GetStringArg(entry, 0);
                            }

                            sb.AppendLine($"\u2605 SpendGas address {ShortenAddress(address)}.");

                            break;
                        }

                    case "Runtime.TransferToken":
                        {
                            var src = GetStringArg(entry, 0);
                            var dst = GetStringArg(entry, 1);
                            var symbol = GetStringArg(entry, 2);
                            var nftNumber = GetStringArg(entry, 3);

                            if (groupSize > 1)
                            {
                                if (transferTokenCounter == 0)
                                {
                                    // Desc line #1.
                                    sb.AppendLine("\u2605 Transfer:");
                                }

                                if (transferTokenCounter == groupSize - 1)
                                {
                                    // Desc line for token #N.
                                    sb.AppendLine($"{symbol} NFT #{ShortenTokenId(nftNumber)}");
                                    sb.AppendLine($"to {dst}.");
                                }
                                else
                                {
                                    // Desc line for tokens #1 ... N-1.
                                    sb.AppendLine($"{symbol} NFT #{ShortenTokenId(nftNumber)},");
                                }
                            }
                            else
                            {
                                sb.AppendLine($"\u2605 Transfer {symbol} NFT #{ShortenTokenId(nftNumber)} to {dst}.");
                            }

                            transferTokenCounter++;

                            break;
                        }
                    case "Runtime.TransferTokens":
                        {
                            string src, dst;
                            if (entry.Arguments[0].Type.ToString() == "Bytes")
                            {
                                src = Serialization.Unserialize(GetByteArrayArg(entry, 0), typeof(Address)).ToString();
                            }
                            else
                            {
                                src = GetStringArg(entry, 0);
                            }
                            if (entry.Arguments[1].Type.ToString() == "Bytes")
                            {
                                dst = Serialization.Unserialize(GetByteArrayArg(entry, 1), typeof(Address)).ToString();
                            }
                            else
                            {
                                dst = GetStringArg(entry, 1);
                            }
                            var symbol = GetStringArg(entry, 2);
                            var amount = GetNumberArg(entry, 3);

                            var token = Tokens.GetToken(symbol, PlatformKind.Phantasma);

                            var total = WalletAmountFormatter.Format(amount, token.Decimals);

                            sb.AppendLine($"\u2605 Transfer {total} {symbol} from {ShortenAddress(src)} to {ShortenAddress(dst)}.");
                            break;
                        }
                    case "market.BuyToken":
                        {
                            var dst = GetStringArg(entry, 0);
                            var symbol = GetStringArg(entry, 1);
                            var nftNumber = GetStringArg(entry, 2);

                            sb.AppendLine($"\u2605 Buy {symbol} NFT #{ShortenTokenId(nftNumber)}.");
                            break;
                        }
                    case "market.CancelSale":
                        {
                            var symbol = GetStringArg(entry, 0);
                            var nftNumber = GetStringArg(entry, 1);

                            sb.AppendLine($"\u2605 Cancel sale of {symbol} NFT #{ShortenTokenId(nftNumber)}.");
                            break;
                        }
                    case "market.SellToken":
                        {
                            var dst = GetStringArg(entry, 0);
                            var tokenSymbol = GetStringArg(entry, 1);
                            var priceSymbol = GetStringArg(entry, 2);
                            var nftNumber = GetStringArg(entry, 3);

                            var priceToken = Tokens.GetToken(priceSymbol, PlatformKind.Phantasma);

                            var price = WalletAmountFormatter.Format(GetNumberArg(entry, 4), priceToken.Decimals);

                            var untilDate = GetTimestampArg(entry, 5);

                            if (groupSize > 1)
                            {
                                if (sellTokenCounter == 0)
                                {
                                    // Desc line #1.
                                    sb.AppendLine("\u2605 Sell:");
                                    sb.AppendLine($"{tokenSymbol} NFT #{ShortenTokenId(nftNumber)},");
                                }
                                else if (sellTokenCounter == groupSize - 1)
                                {
                                    // Desc line #N.
                                    sb.AppendLine($"{tokenSymbol} NFT #{ShortenTokenId(nftNumber)}");
                                    sb.AppendLine($"for {price} {priceSymbol} each, offer valid until {untilDate}.");
                                }
                                else
                                {
                                    // Desc lines #2 ... N-1.
                                    sb.AppendLine($"{tokenSymbol} NFT #{ShortenTokenId(nftNumber)},");
                                }
                            }
                            else
                            {
                                sb.AppendLine($"\u2605 Sell {tokenSymbol} NFT #{ShortenTokenId(nftNumber)} for {price} {priceSymbol}, offer valid until {untilDate}.");
                            }

                            sellTokenCounter++;

                            break;
                        }
                    case "market.EditAuction":
                        {
                            var dst = GetStringArg(entry, 0);
                            var tokenSymbol = GetStringArg(entry, 1);
                            var priceSymbol = GetStringArg(entry, 2);
                            var nftNumber = GetStringArg(entry, 3);

                            var priceToken = Tokens.GetToken(priceSymbol, PlatformKind.Phantasma);

                            var price = WalletAmountFormatter.Format(GetNumberArg(entry, 4), priceToken.Decimals);
                            var endPrice = WalletAmountFormatter.Format(GetNumberArg(entry, 5), priceToken.Decimals);

                            var startDate = GetTimestampArg(entry, 6);
                            var untilDate = GetTimestampArg(entry, 7);
                            var extensionPeriod = GetStringArg(entry, 8);

                            sb.AppendLine($"\u2605 Edit {tokenSymbol} NFT #{ShortenTokenId(nftNumber)} Auction.");
                            break;
                        }
                    case "market.ListToken":
                        {
                            var dst = GetStringArg(entry, 0);
                            var tokenSymbol = GetStringArg(entry, 1);
                            var priceSymbol = GetStringArg(entry, 2);
                            var nftNumber = GetStringArg(entry, 3);

                            var priceToken = Tokens.GetToken(priceSymbol, PlatformKind.Phantasma);

                            var price = WalletAmountFormatter.Format(GetNumberArg(entry, 4), priceToken.Decimals);
                            var endPrice = WalletAmountFormatter.Format(GetNumberArg(entry, 5), priceToken.Decimals);

                            var startDate = GetTimestampArg(entry, 6);
                            var untilDate = GetTimestampArg(entry, 7);
                            var extensionPeriod = GetStringArg(entry, 8);
                            var typeAuction = GetNumberArg(entry, 9);
                            var listingFee = GetStringArg(entry, 10);
                            var listingFeeAddress = GetStringArg(entry, 11);

                            if (typeAuction == 0)
                            {
                                sb.AppendLine($"\u2605 List {tokenSymbol} NFT #{ShortenTokenId(nftNumber)} for a Fixed Auction with a price of {price} {priceSymbol}.");
                                if (devMode)
                                {
                                    sb.AppendLine($"Start date: {startDate} [unix seconds: {startDate.Value}].");
                                    sb.AppendLine($"End date: {untilDate} [unix seconds: {untilDate.Value}].");
                                    sb.AppendLine($"Extension period: {extensionPeriod}.");
                                }
                                break;
                            }
                            else if (typeAuction == 1)
                            {
                                sb.AppendLine($"\u2605 List {tokenSymbol} NFT #{ShortenTokenId(nftNumber)} for a Classic Auction with a starting price of {price} {priceSymbol}.");
                                break;
                            }
                            else if (typeAuction == 2)
                            {
                                sb.AppendLine($"\u2605 List {tokenSymbol} NFT #{ShortenTokenId(nftNumber)} for a Reserve Auction with a reserve price of {price} {priceSymbol}.");
                                break;
                            }
                            else if (typeAuction == 3)
                            {
                                sb.AppendLine($"\u2605 List {tokenSymbol} NFT #{ShortenTokenId(nftNumber)} for a Dutch Auction with a starting price of {price} {priceSymbol} and an end price of {endPrice} {priceSymbol}.");
                                break;
                            }
                            break;
                        }
                    case "market.BidToken":
                        {
                            var dst = GetStringArg(entry, 0);
                            var tokenSymbol = GetStringArg(entry, 1);
                            var nftNumber = GetStringArg(entry, 2);

                            //Token priceToken;
                            //accountManager.GetTokenBySymbol(priceSymbol, PlatformKind.Phantasma, out priceToken);

                            //var price = UnitConversion.ToDecimal(GetNumberArg(entry, 3), priceToken.decimals);

                            var buyingFee = GetStringArg(entry, 4);
                            var buyingFeeAddress = GetStringArg(entry, 5);


                            sb.AppendLine($"\u2605 Bid or Buy {tokenSymbol} NFT #{ShortenTokenId(nftNumber)}.");
                            break;
                        }
                    case "sale.Purchase":
                        {
                            var saleHash = GetStringArg(entry, 1);
                            var tokenSymbol = GetStringArg(entry, 2);
                            var tokenAmount = GetStringArg(entry, 3);

                            var priceToken = Tokens.GetToken(tokenSymbol, PlatformKind.Phantasma);

                            var purchase = WalletAmountFormatter.Format(GetNumberArg(entry, 4), priceToken.Decimals);

                            sb.AppendLine($"\u2605 Participate to sale {saleHash} with {purchase} {tokenSymbol}.");
                            break;
                        }
                    case "Runtime.MintToken":
                        {
                            var owner = GetStringArg(entry, 0);
                            var recepient = GetStringArg(entry, 1);
                            var symbol = GetStringArg(entry, 2);
                            var bytes = GetByteArrayArg(entry, 3);

                            sb.AppendLine($"\u2605 Mint {symbol} NFT from {owner} with {recepient} as recipient.");
                            break;
                        }
                    case "Runtime.BurnTokens":
                        {
                            var address = GetStringArg(entry, 0);
                            var symbol = GetStringArg(entry, 1);
                            var amount = GetNumberArg(entry, 2);

                            var token = Tokens.GetToken(symbol, PlatformKind.Phantasma);

                            var total = WalletAmountFormatter.Format(amount, token.Decimals);

                            sb.AppendLine($"\u2605 Burn {total} {symbol} from {address}.");
                            break;
                        }
                    case "Runtime.BurnToken":
                        {
                            var address = GetStringArg(entry, 0);
                            var symbol = GetStringArg(entry, 1);
                            var nftNumber = GetStringArg(entry, 2);

                            sb.AppendLine($"\u2605 Burn {symbol} NFT #{ShortenTokenId(nftNumber)} from {address}.");
                            break;
                        }
                    case "Runtime.InfuseToken":
                        {
                            var address = GetStringArg(entry, 0);
                            var targetSymbol = GetStringArg(entry, 1);
                            var tokenID = GetStringArg(entry, 2);
                            var infuseSymbol = GetStringArg(entry, 3);
                            var amount = GetNumberArg(entry, 4);
                            var amountString = amount.ToString();

                            var infuseToken = Tokens.GetToken(infuseSymbol, PlatformKind.Phantasma);

                            sb.AppendLine($"\u2605 Infuse {targetSymbol} NFT #{ShortenTokenId(tokenID)} with " + (infuseToken.IsFungible() ? $"{WalletAmountFormatter.Format(amount, infuseToken.Decimals)} {infuseSymbol}." : $"{infuseSymbol} NFT #{ShortenTokenId(amountString)}."));
                            break;
                        }
                    case "Nexus.CreateToken":
                        {
                            var address = GetStringArg(entry, 0);
                            var symbol = GetStringArg(entry, 1);
                            var name = GetStringArg(entry, 2);
                            var maxSupply = GetNumberArg(entry, 3);
                            var decimals = GetNumberArg(entry, 4);
                            var flags = GetNumberArg(entry, 5);
                            var ctScript = GetByteArrayArg(entry, 6);

                            sb.AppendLine($"\u2605 Create token {symbol} with name '{name}', {maxSupply} max supply, {decimals} decimals from {address}.");
                            break;
                        }

                    case "Nexus.CreateOrganization":
                        {
                            var address = GetStringArg(entry, 0);
                            var id = GetStringArg(entry, 1);
                            var name = GetStringArg(entry, 2);
                            var _script = GetByteArrayArg(entry, 3);
                            sb.AppendLine($"\u2605 {address} -> Create Organization '{id}' with name '{name}', with script: {_script}.");
                            break;
                        }

                    case "Organization.AddMember":
                        {
                            var address = GetStringArg(entry, 0);
                            var org_id = GetStringArg(entry, 1);
                            var target = GetStringArg(entry, 2);
                            sb.AppendLine($"\u2605 {address} -> Adding {target} to Organization '{org_id}'.");
                            break;
                        }

                    case "Organization.RemoveMember":
                        {
                            var address = GetStringArg(entry, 0);
                            var org_id = GetStringArg(entry, 1);
                            var target = GetStringArg(entry, 2);
                            sb.AppendLine($"\u2605 {address} -> Removing {target} from Organization '{org_id}'.");
                            break;
                        }

                    case "GHOST.getLockedContent":
                        {
                            var nftSymbol = GetStringArg(entry, 0);
                            var nftID = GetStringArg(entry, 1);

                            sb.AppendLine($"\u2605 Get locked content for {nftSymbol} #{ShortenTokenId(nftID)}.");
                            break;
                        }

                    case "GHOST.mintToken":
                        {
                            var editionId = GetNumberArg(entry, 0);
                            var editionMax = GetNumberArg(entry, 1);
                            var editionMode = GetNumberArg(entry, 2);
                            var creator = GetStringArg(entry, 3);
                            var royalties = GetNumberArg(entry, 4);
                            var mintTicker = GetStringArg(entry, 5);
                            var numOfNfts = GetNumberArg(entry, 6);
                            var name = GetStringArg(entry, 7);
                            var description = GetStringArg(entry, 8);
                            var type = GetStringArg(entry, 9);
                            var imageURL = GetStringArg(entry, 10);
                            var infoURL = GetStringArg(entry, 11);
                            var attributeType1 = GetStringArg(entry, 12);
                            var attributeValue1 = GetStringArg(entry, 13);
                            var attributeType2 = GetStringArg(entry, 14);
                            var attributeValue2 = GetStringArg(entry, 15);
                            var attributeType3 = GetStringArg(entry, 16);
                            var attributeValue3 = GetStringArg(entry, 17);
                            var lockedContent = GetStringArg(entry, 18);
                            var listPrice = GetNumberArg(entry, 19);
                            var listPriceCurrency = GetStringArg(entry, 20);
                            var listLastEndDate = GetTimestampArg(entry, 21);
                            var infusedAsset = GetStringArg(entry, 22);
                            var infusedAmount = GetNumberArg(entry, 23);
                            var hasLocked = GetStringArg(entry, 24);

                            if (editionId > 0)
                            {
                                sb.AppendLine($"\u2605 Mint on existing series #{editionId}, a total of {numOfNfts}x {mintTicker}.");
                            }
                            else
                            {
                                sb.AppendLine($"\u2605 Mint on a new series {numOfNfts}x {mintTicker}, with a {royalties}% royalty and named: {name}.");
                            }
                            if (infusedAmount > 0)
                            {
                                var infusedToken = Tokens.GetToken(infusedAsset, PlatformKind.Phantasma);
                                var infusedAmountFormatted = infusedToken.IsFungible()
                                    ? WalletAmountFormatter.Format(infusedAmount, infusedToken.Decimals)
                                    : infusedAmount.ToString();

                                sb.AppendLine($"\u2605 Infuse {numOfNfts}x {mintTicker} with {infusedAmountFormatted} {infusedAsset} each.");
                            }
                            if (listPrice > 0)
                            {
                                var listPriceToken = Tokens.GetToken(listPriceCurrency, PlatformKind.Phantasma);
                                var listPriceWithDecimals = (listPrice > 0) ? WalletAmountFormatter.Format(listPrice, listPriceToken.Decimals) : "0";

                                sb.AppendLine($"\u2605 Sell {numOfNfts}x {mintTicker}, for {listPriceWithDecimals} {listPriceCurrency}, offer valid until {listLastEndDate}.");
                            }
                            break;
                        }

                    case "pharming.claim":
                        {
                            var address = GetStringArg(entry, 0);
                            var symbol1 = GetStringArg(entry, 1);
                            var symbol2 = GetStringArg(entry, 2);

                            sb.AppendLine($"\u2605 Claiming {symbol1}/{symbol2} Pool rewards");
                            break;
                        }

                    default:
                        sb.AppendLine(entry.ToString());
                        break;
                }

                sb.AppendLine();
            }

            if (sb.Length > 0)
            {
                return (sb.ToString(), null);
            }

            return (null, "Unknown transaction content.");
        }

        // TODO move to SDK, also we have 1 copy of this method in RPC
        private static string VmDynamicVariableToString(VmDynamicVariable v)
        {
            // The NFT screen shows a VM value through the same formatter, so a value reads the same
            // in the signing window and on that screen.
            return WalletTextFormatter.DescribeVmValue(ToVmValue(v));
        }

        /// <summary>
        /// Returns the value as text for a single value, as items for an array and as fields for a
        /// struct. A value of a type this method does not know becomes a text that names the type.
        /// </summary>
        private static VmValue ToVmValue(VmDynamicVariable v)
        {
            switch (v.type)
            {
                case VmType.String:
                    return VmValue.FromText(v.GetString());
                case VmType.Int8:
                    return VmValue.FromText(v.GetInt8().ToString());
                case VmType.Int16:
                    return VmValue.FromText(v.GetUInt16().ToString());
                case VmType.Int32:
                    return VmValue.FromText(v.GetUInt32().ToString());
                case VmType.Int64:
                    return VmValue.FromText(v.GetUInt64().ToString());
                case VmType.Int256:
                    return VmValue.FromText(v.GetUInt256().ToString());
                case VmType.Bytes:
                    return VmValue.FromText(v.GetBytes().ToHex());
                case VmType.Bytes16:
                    return VmValue.FromText(v.data == null ? "" : ((Bytes16)v.data).bytes.ToHex());
                case VmType.Bytes32:
                    return VmValue.FromText(v.data == null ? "" : ((Bytes32)v.data).bytes.ToHex());
                case VmType.Bytes64:
                    return VmValue.FromText(v.data == null ? "" : ((Bytes64)v.data).bytes.ToHex());
                case VmType.Dynamic when v.data is VmDynamicVariable inner:
                    // A Dynamic value holds another value of that value's own type. The SDK reads it as
                    // a Dynamic around that value, as the chain stores it, so the value inside is shown.
                    return ToVmValue(inner);
                case VmType.Struct when v.data is VmDynamicStruct structure:
                    return StructToVmValue(structure);
                case VmType.Array_Struct when v.data is VmStructArray structArray:
                    return VmValue.FromItems((structArray.structs ?? Array.Empty<VmDynamicStruct>()).Select(StructToVmValue).ToArray());
                case VmType.Array_Dynamic when v.data is VmDynamicVariable[] items:
                    // Each item of an Array_Dynamic carries its own type.
                    return VmValue.FromItems(items.Select(ToVmValue).ToArray());
                default:
                    // Every other array holds plain values of its item type, for example a string[]
                    // for an Array_String. Each element is read as a value of that type.
                    if ((v.type & VmType.Array) == VmType.Array && v.data is Array elements)
                    {
                        var itemType = v.type & ~VmType.Array;
                        return VmValue.FromItems(elements.Cast<object>()
                            .Select(element => ToVmValue(new VmDynamicVariable { type = itemType, data = element }))
                            .ToArray());
                    }

                    return VmValue.FromText($"(unsupported VmDynamicVariable type {v.type})");
            }
        }

        private static VmValue StructToVmValue(VmDynamicStruct structure)
        {
            var fields = new Dictionary<string, VmValue>();
            foreach (var field in structure.fields ?? Array.Empty<VmNamedDynamicVariable>())
            {
                fields[field.name.data] = ToVmValue(field.value);
            }

            return VmValue.FromFields(fields);
        }

        /// <summary>
        /// Appends one field of token metadata as its own line. The contract seal is written out in
        /// sentences, because a seal cannot be removed once it is set.
        /// </summary>
        private static void AppendTokenMetadataField(StringBuilder sb, VmNamedDynamicVariable field, string symbol)
        {
            sb.AppendLine();

            // The chain takes the seal only as the Int64 1. Any other value under that key is shown as
            // it is, and the chain refuses it.
            if (field.name.data == StandardMeta.Token.sealed_contract.data && field.value.type == VmType.Int64 && field.value.data is long seal && seal == 1)
            {
                sb.AppendLine($"This seals {symbol} against contracts. The token can never get a VM contract. The seal cannot be removed.");
                return;
            }

            var value = VmDynamicVariableToString(field.value);
            if (value.Length > 100)
            {
                value = $"{value.Substring(0, 100)}... [Cannot display whole value, too long: {value.Length}]";
            }
            sb.AppendLine($"\u2022 {field.name.data}: {value}");
        }

        private static string FormatCarbonInstanceId(ulong instanceId)
        {
            return ShortenTokenId(instanceId.ToString());
        }

        private static string FormatCarbonInstanceId(VmDynamicVariable instanceId)
        {
            return ShortenTokenId(VmDynamicVariableToString(instanceId));
        }

        private static string FormatCarbonAddress(Bytes32 address)
        {
            return ShortenAddress(Address.FromBytes(address.bytes).ToString());
        }

        private static void ResolveTokenByCarbonId(ulong tokenId, out string symbol, out uint decimals)
        {
            var token = Tokens.GetTokenByCarbonId(tokenId, PlatformKind.Phantasma);
            if (string.IsNullOrWhiteSpace(token.Symbol))
            {
                throw new TokenMappingException($"Cannot load token symbol for carbon ID {tokenId}");
            }

            symbol = token.Symbol;
            decimals = token.Decimals;
        }

        private static string FormatCarbonAmount(BigInteger amount, ulong tokenId, out string symbol)
        {
            ResolveTokenByCarbonId(tokenId, out symbol, out var decimals);
            return WalletAmountFormatter.Format(amount, decimals, MoneyFormatType.Long);
        }

        private static void AppendCarbonFungibleTransfer(StringBuilder sb, ulong tokenId, BigInteger amount, Bytes32 from, Bytes32 to)
        {
            var formattedAmount = FormatCarbonAmount(amount, tokenId, out var symbol);
            sb.AppendLine($"\u2605 Transfer {formattedAmount} {symbol}");
            sb.AppendLine($"From: {FormatCarbonAddress(from)}");
            sb.AppendLine($"To: {FormatCarbonAddress(to)}");
        }

        private static void AppendCarbonNonFungibleTransfer(StringBuilder sb, ulong tokenId, IEnumerable<ulong> instanceIds, Bytes32 from, Bytes32 to)
        {
            ResolveTokenByCarbonId(tokenId, out var symbol, out _);
            var ids = (instanceIds ?? Array.Empty<ulong>()).Select(FormatCarbonInstanceId).ToArray();
            var noun = ids.Length == 1 ? "NFT" : "NFTs";
            var idText = ids.Length == 0 ? "unknown" : string.Join(", #", ids);
            sb.AppendLine($"\u2605 Transfer {symbol} {noun} #{idText}");
            sb.AppendLine($"From: {FormatCarbonAddress(from)}");
            sb.AppendLine($"To: {FormatCarbonAddress(to)}");
        }

        private static void AppendCarbonFungibleBurn(StringBuilder sb, ulong tokenId, BigInteger amount, Bytes32 from)
        {
            var formattedAmount = FormatCarbonAmount(amount, tokenId, out var symbol);
            sb.AppendLine($"★ Burn {formattedAmount} {symbol}");
            sb.AppendLine($"From: {FormatCarbonAddress(from)}");
        }

        private static void AppendCarbonNonFungibleBurn(StringBuilder sb, ulong tokenId, ulong instanceId, Bytes32 from)
        {
            ResolveTokenByCarbonId(tokenId, out var symbol, out _);
            sb.AppendLine($"★ Burn {symbol} NFT #{FormatCarbonInstanceId(instanceId)}");
            sb.AppendLine($"From: {FormatCarbonAddress(from)}");
        }

        private static string FormatMarketPrice(IntX price, ulong quoteTokenId, out string quoteSymbol)
        {
            ResolveTokenByCarbonId(quoteTokenId, out quoteSymbol, out var decimals);
            return WalletAmountFormatter.Format((BigInteger)price, decimals, MoneyFormatType.Long);
        }

        private static string FormatMarketPrice(IntX price, string quoteSymbol, out string resolvedSymbol)
        {
            resolvedSymbol = string.IsNullOrWhiteSpace(quoteSymbol) ? "UNKNOWN" : quoteSymbol;
            if (!string.IsNullOrWhiteSpace(quoteSymbol) && Tokens.GetToken(quoteSymbol, PlatformKind.Phantasma, out var token))
            {
                if (!string.IsNullOrWhiteSpace(token.Symbol))
                {
                    resolvedSymbol = token.Symbol;
                }
                return WalletAmountFormatter.Format((BigInteger)price, token.Decimals, MoneyFormatType.Long);
            }

            return price.ToString();
        }

        private static string FormatMarketEndDate(long endDate)
        {
            if (endDate <= 0)
            {
                return "unknown";
            }

            // Carbon dates are int64 seconds; clamp to Timestamp range to avoid overflow.
            var clamped = endDate > uint.MaxValue ? uint.MaxValue : (uint)endDate;
            return new Timestamp(clamped).ToString();
        }

        public static void FromTxMsgCall(TxMsgCall call, StringBuilder sb)
        {
            switch ((ModuleId)call.moduleId)
            {
                case ModuleId.Governance:
                    {
                        sb.AppendLine("Governance module: Unknown call");
                        break;
                    }
                case ModuleId.Token:
                    {
                        switch ((TokenContract_Methods)call.methodId)
                        {
                            case TokenContract_Methods.CreateToken:
                                {
                                    var tokenInfo = CarbonBlob.New<TokenInfo>(call.args);
                                    sb.AppendLine($"\u2605 Create token with symbol {tokenInfo.symbol.data}");

                                    sb.AppendLine();
                                    sb.AppendLine($"Owner: {Address.FromBytes(tokenInfo.owner.bytes)}");
                                    sb.AppendLine($"Max supply: {tokenInfo.maxSupply}");
                                    sb.AppendLine($"Decimals: {tokenInfo.decimals}");
                                    sb.AppendLine($"Is NFT: {tokenInfo.flags == PhantasmaPhoenix.Protocol.Carbon.Blockchain.Modules.TokenFlags.NonFungible}");

                                    sb.AppendLine();
                                    sb.AppendLine($"METADATA:");
                                    var metadata = CarbonBlob.New<VmDynamicStruct>(tokenInfo.metadata);
                                    foreach (var f in metadata.fields)
                                    {
                                        AppendTokenMetadataField(sb, f, tokenInfo.symbol.data);
                                    }

                                    break;
                                }
                            case TokenContract_Methods.UpdateTokenMetadata:
                                {
                                    var update = CarbonBlob.New<UpdateTokenMetadataArgs>(call.args);
                                    ResolveTokenByCarbonId(update.tokenId, out var tokenSymbol, out _);
                                    sb.AppendLine($"\u2605 Change the metadata of token {tokenSymbol}");

                                    foreach (var f in update.metadata.fields)
                                    {
                                        // The chain merges an update into the stored metadata. It reads only
                                        // an empty Array_Dynamic as the removal of a field.
                                        if (f.value.type == VmType.Array_Dynamic && f.value.data is VmDynamicVariable[] items && items.Length == 0)
                                        {
                                            sb.AppendLine();
                                            sb.AppendLine($"\u2022 {f.name.data}: removed");
                                            continue;
                                        }

                                        AppendTokenMetadataField(sb, f, tokenSymbol);
                                    }

                                    break;
                                }
                            case TokenContract_Methods.CreateTokenSeries:
                                {
                                    // Skipping 8 bytes of token ID
                                    var seriesInfo = CarbonBlob.New<SeriesInfo>(call.args, 8);

                                    sb.AppendLine($"\u2605 Create series");
                                    sb.AppendLine($"Max mint: {seriesInfo.maxMint}");
                                    sb.AppendLine($"Max supply: {seriesInfo.maxSupply}");

                                    break;
                                }
                            case TokenContract_Methods.MintNonFungible:
                                {
                                    sb.AppendLine("Token module: MintNonFungible");
                                    break;
                                }
                            case TokenContract_Methods.MintFungible:
                                {
                                    sb.AppendLine("Token module: MintFungible");
                                    break;
                                }
                            case TokenContract_Methods.TransferFungible:
                                {
                                    // Contract-call TransferFungible args are not the same shape as a top-level
                                    // TxMsgTransferFungible.
                                    var transfer = CarbonBlob.New<TransferFungibleArgs>(call.args);
                                    AppendCarbonFungibleTransfer(sb, transfer.tokenId, (BigInteger)transfer.amount, transfer.from, transfer.to);
                                    break;
                                }
                            case TokenContract_Methods.TransferNonFungible:
                                {
                                    var transfer = CarbonBlob.New<TransferNonFungibleArgs>(call.args);
                                    AppendCarbonNonFungibleTransfer(sb, transfer.tokenId, transfer.instanceIds, transfer.from, transfer.to);
                                    break;
                                }
                            default:
                                sb.AppendLine($"Token module: {(TokenContract_Methods)call.methodId}");
                                break;
                        }
                        break;
                    }
                case ModuleId.Market:
                    {
                        if (call.args == null || call.args.Length == 0)
                        {
                            sb.AppendLine($"Market module: {(MarketContract_Methods)call.methodId}");
                            break;
                        }

                        // If decoding fails, fall back to a generic label; token mapping errors should surface.
                        try
                        {
                            switch ((MarketContract_Methods)call.methodId)
                            {
                                case MarketContract_Methods.SellToken:
                                    {
                                        var args = CarbonBlob.New<MarketSellTokenArgs>(call.args);
                                        ResolveTokenByCarbonId(args.tokenId, out var tokenSymbol, out _);
                                        var instanceId = FormatCarbonInstanceId(args.instanceId);
                                        var price = FormatMarketPrice(args.price, args.quoteTokenId, out var quoteSymbol);
                                        var untilDate = FormatMarketEndDate(args.endDate);
                                        sb.AppendLine($"\u2605 Sell {tokenSymbol} NFT #{instanceId} for {price} {quoteSymbol}, offer valid until {untilDate}.");
                                        break;
                                    }
                                case MarketContract_Methods.SellTokenById:
                                    {
                                        var args = CarbonBlob.New<MarketSellTokenByIdArgs>(call.args);
                                        var tokenSymbol = string.IsNullOrWhiteSpace(args.symbol.data) ? "Unknown token" : args.symbol.data;
                                        var instanceId = FormatCarbonInstanceId(args.instanceId);
                                        var price = FormatMarketPrice(args.price, args.quoteSymbol.data, out var quoteSymbol);
                                        var untilDate = FormatMarketEndDate(args.endDate);
                                        sb.AppendLine($"\u2605 Sell {tokenSymbol} NFT #{instanceId} for {price} {quoteSymbol}, offer valid until {untilDate}.");
                                        break;
                                    }
                                case MarketContract_Methods.CancelSale:
                                    {
                                        var args = CarbonBlob.New<MarketCancelSaleArgs>(call.args);
                                        ResolveTokenByCarbonId(args.tokenId, out var tokenSymbol, out _);
                                        var instanceId = FormatCarbonInstanceId(args.instanceId);
                                        sb.AppendLine($"\u2605 Cancel sale of {tokenSymbol} NFT #{instanceId}.");
                                        break;
                                    }
                                case MarketContract_Methods.CancelSaleById:
                                    {
                                        var args = CarbonBlob.New<MarketCancelSaleByIdArgs>(call.args);
                                        var tokenSymbol = string.IsNullOrWhiteSpace(args.symbol.data) ? "Unknown token" : args.symbol.data;
                                        var instanceId = FormatCarbonInstanceId(args.instanceId);
                                        sb.AppendLine($"\u2605 Cancel sale of {tokenSymbol} NFT #{instanceId}.");
                                        break;
                                    }
                                case MarketContract_Methods.BuyToken:
                                    {
                                        var args = CarbonBlob.New<MarketBuyTokenArgs>(call.args);
                                        ResolveTokenByCarbonId(args.tokenId, out var tokenSymbol, out _);
                                        var instanceId = FormatCarbonInstanceId(args.instanceId);
                                        sb.AppendLine($"\u2605 Buy {tokenSymbol} NFT #{instanceId}.");
                                        break;
                                    }
                                case MarketContract_Methods.BuyTokenById:
                                    {
                                        var args = CarbonBlob.New<MarketBuyTokenByIdArgs>(call.args);
                                        var tokenSymbol = string.IsNullOrWhiteSpace(args.symbol.data) ? "Unknown token" : args.symbol.data;
                                        var instanceId = FormatCarbonInstanceId(args.instanceId);
                                        sb.AppendLine($"\u2605 Buy {tokenSymbol} NFT #{instanceId}.");
                                        break;
                                    }
                                case MarketContract_Methods.GetTokenListingCount:
                                    {
                                        var args = CarbonBlob.New<MarketGetTokenListingCountArgs>(call.args);
                                        ResolveTokenByCarbonId(args.tokenId, out var tokenSymbol, out _);
                                        sb.AppendLine($"Market module: Listing count for {tokenSymbol}.");
                                        break;
                                    }
                                case MarketContract_Methods.GetTokenListingInfo:
                                    {
                                        var args = CarbonBlob.New<MarketGetTokenListingInfoArgs>(call.args);
                                        ResolveTokenByCarbonId(args.tokenId, out var tokenSymbol, out _);
                                        var instanceId = FormatCarbonInstanceId(args.instanceId);
                                        sb.AppendLine($"Market module: Listing info for {tokenSymbol} NFT #{instanceId}.");
                                        break;
                                    }
                                case MarketContract_Methods.GetTokenListingInfoById:
                                    {
                                        var args = CarbonBlob.New<MarketGetTokenListingInfoByIdArgs>(call.args);
                                        var tokenSymbol = string.IsNullOrWhiteSpace(args.symbol.data) ? "Unknown token" : args.symbol.data;
                                        var instanceId = FormatCarbonInstanceId(args.instanceId);
                                        sb.AppendLine($"Market module: Listing info for {tokenSymbol} NFT #{instanceId}.");
                                        break;
                                    }
                                default:
                                    sb.AppendLine($"Market module: {(MarketContract_Methods)call.methodId}");
                                    break;
                            }
                        }
                        catch (TokenMappingException)
                        {
                            throw;
                        }
                        catch
                        {
                            sb.AppendLine($"Market module: {(MarketContract_Methods)call.methodId}");
                        }

                        break;
                    }
                default:
                    sb.AppendLine($"Call to unknown module {call.moduleId}");
                    break;
            }
        }

        public static void FromTxMsgCall_Multi(TxMsgCall_Multi call, StringBuilder sb)
        {
            foreach (var c in call.calls)
            {
                FromTxMsgCall(c, sb);
            }
            return;
        }

        // Hook used to lazily load a single Carbon token by its id when description parsing
        // references a token that is not in the in-memory token list yet (e.g. a token created
        // after the wallet last loaded its full token list). Wired by AccountManager at startup;
        // tests can substitute a fake. Returns true if the token became available afterwards.
        // When unset or returning false, the original token mapping error surfaces (previous
        // behaviour), so genuinely unknown token ids still fail loudly.
        public static Func<ulong, CancellationToken, Task<bool>> MissingCarbonTokenLoader;

        public static async Task<(string Description, string Error)> GetCarbonDescriptionAsync(TxMsg txMsg, bool devMode, CancellationToken cancellationToken = default)
        {
            var sb = new StringBuilder();

            // Carbon ids we already tried to lazily load. Each distinct id is attempted at most
            // once, so a token that still cannot be resolved after a fetch surfaces the error
            // instead of looping; this also bounds the retry loop.
            var attemptedCarbonIds = new HashSet<ulong>();

            while (true)
            {
                sb.Clear();
                try
                {
                    BuildCarbonDescription(txMsg, sb);
                    break;
                }
                catch (TokenMappingException ex) when (ex.CarbonId.HasValue && !attemptedCarbonIds.Contains(ex.CarbonId.Value) && MissingCarbonTokenLoader != null)
                {
                    // A referenced Carbon token id is missing from the loaded token list. Try a
                    // one-off lazy fetch of just that token by carbon id, then rebuild, instead
                    // of hard-failing the whole signing prompt.
                    var carbonId = ex.CarbonId.Value;
                    attemptedCarbonIds.Add(carbonId);

                    var loaded = await MissingCarbonTokenLoader(carbonId, cancellationToken);
                    if (!loaded)
                    {
                        throw; // genuinely unknown token id -> surface the original mapping error
                    }
                    // Token is now available; loop and rebuild the description.
                }
            }

            if (sb.Length > 0)
            {
                return (sb.ToString(), null);
            }

            return (null, "Unknown transaction content.");
        }

        // Builds the human-readable Carbon transaction description into sb. Throws
        // TokenMappingException (carrying the carbon id) when a referenced token id cannot be
        // resolved; GetCarbonDescriptionAsync turns that into a lazy token fetch + retry.
        private static void BuildCarbonDescription(TxMsg txMsg, StringBuilder sb)
        {
            switch (txMsg.type)
            {
                case TxTypes.Call:
                    {
                        FromTxMsgCall((TxMsgCall)txMsg.msg, sb);
                        break;
                    }
                case TxTypes.Call_Multi:
                    {
                        FromTxMsgCall_Multi((TxMsgCall_Multi)txMsg.msg, sb);
                        break;
                    }
                case TxTypes.MintFungible:
                    {
                        var mint = (TxMsgMintFungible)txMsg.msg;
                        var formattedAmount = FormatCarbonAmount((BigInteger)mint.amount, mint.tokenId, out var symbol);

                        sb.AppendLine($"\u2605 Mint {formattedAmount} {symbol}");
                        sb.AppendLine($"To address: {Address.FromBytes(mint.to.bytes)}");
                        break;
                    }
                case TxTypes.Phantasma:
                    sb.AppendLine("Script tx: Unknown");
                    // var txMsgPhantasma = (TxMsgPhantasma)txMsg.msg;
                    // TODO describe txMsgPhantasma.script;
                    break;
                case TxTypes.TransferFungible:
                    {
                        var transfer = (TxMsgTransferFungible)txMsg.msg;
                        AppendCarbonFungibleTransfer(sb, transfer.tokenId, (BigInteger)transfer.amount, txMsg.gasFrom, transfer.to);
                        break;
                    }
                case TxTypes.TransferFungible_GasPayer:
                    {
                        var transfer = (TxMsgTransferFungible_GasPayer)txMsg.msg;
                        AppendCarbonFungibleTransfer(sb, transfer.tokenId, (BigInteger)transfer.amount, transfer.from, transfer.to);
                        break;
                    }
                case TxTypes.MintNonFungible:
                    {
                        var mint = (TxMsgMintNonFungible)txMsg.msg;

                        sb.AppendLine($"\u2605 NFT mint");
                        sb.AppendLine($"To address: {Address.FromBytes(mint.to.bytes)}");
                        break;
                    }
                // NFT transfers and burns arrive from dapps in these forms, and they reach the
                // signing prompt as they are. The text "Call: <type>" tells the user nothing, and
                // the fields of these messages can be read into a full sentence.
                case TxTypes.TransferNonFungible_Single:
                    {
                        var transfer = (TxMsgTransferNonFungible_Single)txMsg.msg;
                        AppendCarbonNonFungibleTransfer(sb, transfer.tokenId, new[] { transfer.instanceId }, txMsg.gasFrom, transfer.to);
                        break;
                    }
                case TxTypes.TransferNonFungible_Single_GasPayer:
                    {
                        var transfer = (TxMsgTransferNonFungible_Single_GasPayer)txMsg.msg;
                        AppendCarbonNonFungibleTransfer(sb, transfer.tokenId, new[] { transfer.instanceId }, transfer.from, transfer.to);
                        break;
                    }
                case TxTypes.TransferNonFungible_Multi:
                    {
                        var transfer = (TxMsgTransferNonFungible_Multi)txMsg.msg;
                        AppendCarbonNonFungibleTransfer(sb, transfer.tokenId, transfer.instanceIds, txMsg.gasFrom, transfer.to);
                        break;
                    }
                case TxTypes.TransferNonFungible_Multi_GasPayer:
                    {
                        var transfer = (TxMsgTransferNonFungible_Multi_GasPayer)txMsg.msg;
                        AppendCarbonNonFungibleTransfer(sb, transfer.tokenId, transfer.instanceIds, transfer.from, transfer.to);
                        break;
                    }
                case TxTypes.BurnFungible:
                    {
                        var burn = (TxMsgBurnFungible)txMsg.msg;
                        AppendCarbonFungibleBurn(sb, burn.tokenId, (BigInteger)burn.amount, txMsg.gasFrom);
                        break;
                    }
                case TxTypes.BurnFungible_GasPayer:
                    {
                        var burn = (TxMsgBurnFungible_GasPayer)txMsg.msg;
                        AppendCarbonFungibleBurn(sb, burn.tokenId, (BigInteger)burn.amount, burn.from);
                        break;
                    }
                case TxTypes.BurnNonFungible:
                    {
                        var burn = (TxMsgBurnNonFungible)txMsg.msg;
                        AppendCarbonNonFungibleBurn(sb, burn.tokenId, burn.instanceId, txMsg.gasFrom);
                        break;
                    }
                case TxTypes.BurnNonFungible_GasPayer:
                    {
                        var burn = (TxMsgBurnNonFungible_GasPayer)txMsg.msg;
                        AppendCarbonNonFungibleBurn(sb, burn.tokenId, burn.instanceId, burn.from);
                        break;
                    }
                case TxTypes.Trade:
                    sb.AppendLine($"Call: {txMsg.type}");
                    break;
                default:
                    sb.AppendLine($"Unknown call: {txMsg.type}");
                    break;
            }
        }
    }
}
