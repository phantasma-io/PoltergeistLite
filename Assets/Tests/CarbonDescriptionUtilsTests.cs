using NUnit.Framework;
using PhantasmaPhoenix.Protocol.Carbon;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.Modules;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain.Vm;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Phantasma.Tests
{
    public class CarbonDescriptionUtilsTests
    {
        private static Type DescriptionUtilsType => LoadedTypes.Find("Poltergeist.DescriptionUtils");

        private static Type TokensType => LoadedTypes.Find("Tokens");

        private static Type TokenResultType => LoadedTypes.Find("PhantasmaPhoenix.RPC.Models.TokenResult");

        private static void ResetTokens()
        {
            Assert.NotNull(TokensType, "Failed to resolve Tokens from Assembly-CSharp.");
            TokensType.GetMethod("Reset", BindingFlags.Public | BindingFlags.Static).Invoke(null, Array.Empty<object>());
        }

        private static void AddToken(string symbol, uint decimals, ulong carbonId, string flags = "Fungible")
        {
            Assert.NotNull(TokensType, "Failed to resolve Tokens from Assembly-CSharp.");
            Assert.NotNull(TokenResultType, "Failed to resolve PhantasmaPhoenix.RPC.Models.TokenResult.");

            var token = Activator.CreateInstance(TokenResultType);
            TokenResultType.GetProperty("Symbol").SetValue(token, symbol);
            TokenResultType.GetProperty("Name").SetValue(token, symbol);
            TokenResultType.GetProperty("Decimals").SetValue(token, decimals);
            TokenResultType.GetProperty("CarbonId").SetValue(token, carbonId.ToString());
            TokenResultType.GetProperty("Flags").SetValue(token, flags);

            TokensType.GetMethod("AddToken", BindingFlags.Public | BindingFlags.Static).Invoke(null, new[] { token });
        }

        // Sets (or clears with null) the static DescriptionUtils.MissingCarbonTokenLoader hook so
        // tests can simulate a lazy single-token fetch without a live RPC or AccountManager.
        private static void SetMissingCarbonTokenLoader(Func<ulong, CancellationToken, Task<bool>> loader)
        {
            Assert.NotNull(DescriptionUtilsType, "Failed to resolve Poltergeist.DescriptionUtils from Assembly-CSharp.");
            var field = DescriptionUtilsType.GetField("MissingCarbonTokenLoader", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(field, "Failed to find DescriptionUtils.MissingCarbonTokenLoader.");
            field.SetValue(null, loader);
        }

        [SetUp]
        public void SetUp()
        {
            ResetTokens();
            AddToken("KCAL", 10, 1);
            AddToken("SOUL", 8, 2);
            AddToken("GHOST", 0, 11, "Transferable, Burnable");
            // Default to no lazy loader so seeded-token tests exercise the direct path.
            SetMissingCarbonTokenLoader(null);
        }

        [TearDown]
        public void TearDown()
        {
            // Avoid leaking the hook into other tests.
            SetMissingCarbonTokenLoader(null);
            ResetTokens();
        }

        private static async Task<(string Description, string Error)> GetCarbonDescriptionAsync(TxMsg tx)
        {
            Assert.NotNull(DescriptionUtilsType, "Failed to resolve Poltergeist.DescriptionUtils from Assembly-CSharp.");

            var method = DescriptionUtilsType.GetMethod("GetCarbonDescriptionAsync", BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(method, "Failed to find DescriptionUtils.GetCarbonDescriptionAsync.");

            var task = (Task<(string Description, string Error)>)method.Invoke(null, new object[] { tx, false, CancellationToken.None });
            return await task;
        }

        private static Bytes32 Bytes32From(byte start)
        {
            return new Bytes32(Enumerable.Range(start, 32).Select(x => (byte)x).ToArray());
        }

        [Test]
        public async Task GetCarbonDescriptionAsync_FormatsMarketplaceBuyAndFeeTransfer()
        {
            /*
             * Token.TransferFungible inside a contract call uses TransferFungibleArgs, not the shorter
             * top-level TxMsgTransferFungible payload used by TxTypes.TransferFungible. Market.BuyToken
             * does not carry a max price, so the signing prompt must not display a fetched price as if
             * it was part of the signed transaction.
             */
            var kcalTransfer = CarbonBlob.Serialize(new TransferFungibleArgs
            {
                to = Bytes32From(97),
                from = Bytes32From(65),
                tokenId = 1,
                amount = new IntX(1234567890)
            });
            var buyArgs = CarbonBlob.Serialize(new MarketBuyTokenArgs
            {
                from = Bytes32From(65),
                tokenId = 11,
                instanceId = 4294973013
            });

            var tx = new TxMsg
            {
                type = TxTypes.Call_Multi,
                expiry = 0,
                maxGas = 1000,
                maxData = 0,
                gasFrom = Bytes32From(129),
                payload = new SmallString("test"),
                msg = new TxMsgCall_Multi
                {
                    calls = new[]
                    {
                        new TxMsgCall
                        {
                            moduleId = (uint)ModuleId.Market,
                            methodId = (uint)MarketContract_Methods.BuyToken,
                            args = buyArgs
                        },
                        new TxMsgCall
                        {
                            moduleId = (uint)ModuleId.Token,
                            methodId = (uint)TokenContract_Methods.TransferFungible,
                            args = kcalTransfer
                        }
                    }
                }
            };

            var (description, error) = await GetCarbonDescriptionAsync(tx);

            Assert.IsNull(error);
            Assert.That(description, Does.Contain("Buy GHOST NFT #4294973013."));
            Assert.That(description, Does.Contain("Transfer 0.123456789 KCAL"));
            Assert.That(description.Split(new[] { "\u2605 Transfer" }, StringSplitOptions.None).Length - 1, Is.EqualTo(1));
            Assert.That(description, Does.Not.Contain("Fetched"));
            Assert.That(description, Does.Not.Contain("SOUL"));
            Assert.That(description, Does.Not.Contain("tokenId:"));
            Assert.That(description, Does.Not.Contain("amount: 1234567890"));
        }

        [Test]
        public async Task GetCarbonDescriptionAsync_LazilyLoadsMissingTokenByCarbonId()
        {
            /*
             * A token referenced by its Carbon id may not be in the loaded token list yet (for
             * example a token created after the wallet last loaded its full token list). The
             * description layer must lazily load just that token via MissingCarbonTokenLoader and
             * still produce a description, instead of hard-failing the signing prompt.
             */
            const ulong missingCarbonId = 105;
            var loaderCalls = 0;

            SetMissingCarbonTokenLoader((carbonId, cancellationToken) =>
            {
                loaderCalls++;
                // Simulate a successful single-token fetch by adding the token to the list.
                if (carbonId == missingCarbonId)
                {
                    AddToken("ALIEN", 18, missingCarbonId, "Transferable, Burnable, Fungible, Divisible, Finite");
                    return Task.FromResult(true);
                }

                return Task.FromResult(false);
            });

            var alienTransfer = CarbonBlob.Serialize(new TransferFungibleArgs
            {
                to = Bytes32From(97),
                from = Bytes32From(65),
                tokenId = missingCarbonId,
                amount = new IntX(1234567890)
            });

            var tx = new TxMsg
            {
                type = TxTypes.Call,
                expiry = 0,
                maxGas = 1000,
                maxData = 0,
                gasFrom = Bytes32From(129),
                payload = new SmallString("test"),
                msg = new TxMsgCall
                {
                    moduleId = (uint)ModuleId.Token,
                    methodId = (uint)TokenContract_Methods.TransferFungible,
                    args = alienTransfer
                }
            };

            var (description, error) = await GetCarbonDescriptionAsync(tx);

            Assert.IsNull(error);
            Assert.AreEqual(1, loaderCalls, "Loader should be invoked exactly once for the missing token.");
            Assert.That(description, Does.Contain("ALIEN"));
            Assert.That(description, Does.Contain("★ Transfer"));
        }

        [Test]
        public void GetCarbonDescriptionAsync_SurfacesMappingErrorWhenLazyLoadFails()
        {
            /*
             * When the missing token cannot be lazily loaded (genuinely unknown id or fetch
             * failure), the original token mapping error must still surface rather than being
             * silently swallowed, so the user is never shown a misleading partial description.
             */
            const ulong missingCarbonId = 105;
            var loaderCalls = 0;

            SetMissingCarbonTokenLoader((carbonId, cancellationToken) =>
            {
                loaderCalls++;
                return Task.FromResult(false);
            });

            var alienTransfer = CarbonBlob.Serialize(new TransferFungibleArgs
            {
                to = Bytes32From(97),
                from = Bytes32From(65),
                tokenId = missingCarbonId,
                amount = new IntX(1234567890)
            });

            var tx = new TxMsg
            {
                type = TxTypes.Call,
                expiry = 0,
                maxGas = 1000,
                maxData = 0,
                gasFrom = Bytes32From(129),
                payload = new SmallString("test"),
                msg = new TxMsgCall
                {
                    moduleId = (uint)ModuleId.Token,
                    methodId = (uint)TokenContract_Methods.TransferFungible,
                    args = alienTransfer
                }
            };

            // Type is resolved by name because the test assembly does not reference Assembly-CSharp.
            var exception = Assert.CatchAsync(async () => await GetCarbonDescriptionAsync(tx));
            Assert.AreEqual("TokenMappingException", exception.GetType().Name);
            Assert.AreEqual(1, loaderCalls, "Loader should be attempted exactly once.");

            var carbonIdValue = exception.GetType().GetProperty("CarbonId").GetValue(exception);
            Assert.AreEqual((ulong)missingCarbonId, carbonIdValue);
        }

        [Test]
        public async Task GetCarbonDescriptionAsync_DescribesANativeNftTransferAndBurn()
        {
            // The native NFT messages reach the signing prompt as they are. They have to describe
            // what they do. Falling back to the text "Call: <type>" tells the user nothing, and
            // nobody can agree to that.
            var transfer = new TxMsg
            {
                type = TxTypes.TransferNonFungible_Multi,
                gasFrom = Bytes32From(1),
                payload = new SmallString("test"),
                msg = new TxMsgTransferNonFungible_Multi
                {
                    to = Bytes32From(2),
                    tokenId = 11,
                    instanceIds = new ulong[] { 123, 456 }
                }
            };

            var (transferDescription, transferError) = await GetCarbonDescriptionAsync(transfer);
            Assert.IsNull(transferError);
            StringAssert.Contains("Transfer GHOST NFTs #123, #456", transferDescription);
            StringAssert.DoesNotContain("Call:", transferDescription);

            var burn = new TxMsg
            {
                type = TxTypes.BurnNonFungible,
                gasFrom = Bytes32From(3),
                payload = new SmallString("test"),
                msg = new TxMsgBurnNonFungible { tokenId = 11, instanceId = 777 }
            };

            var (burnDescription, burnError) = await GetCarbonDescriptionAsync(burn);
            Assert.IsNull(burnError);
            StringAssert.Contains("Burn GHOST NFT #777", burnDescription);
        }

        [Test]
        public async Task GetCarbonDescriptionAsync_ShowsTheValueInsideADynamicMetadataField()
        {
            // A dApp's CreateToken carries the token metadata as a struct of typed values. A Dynamic
            // value holds a value of its own type, and the SDK reads it back as a Dynamic around that
            // value. The prompt shows the value inside, as it shows a plain field.
            var metadata = new VmDynamicStruct
            {
                fields = new[]
                {
                    new VmNamedDynamicVariable { name = new SmallString("level"), value = new VmDynamicVariable { type = VmType.Dynamic, data = new VmDynamicVariable(7L) } },
                    new VmNamedDynamicVariable { name = new SmallString("name"), value = new VmDynamicVariable("Dynamic test token") }
                }
            };
            var tokenInfo = CarbonBlob.Serialize(new TokenInfo
            {
                maxSupply = new IntX(1000),
                flags = TokenFlags.None,
                decimals = 0,
                owner = Bytes32From(1),
                symbol = new SmallString("DYNTEST"),
                metadata = CarbonBlob.Serialize(metadata)
            });

            var tx = new TxMsg
            {
                type = TxTypes.Call,
                gasFrom = Bytes32From(1),
                payload = new SmallString("test"),
                msg = new TxMsgCall
                {
                    moduleId = (uint)ModuleId.Token,
                    methodId = (uint)TokenContract_Methods.CreateToken,
                    args = tokenInfo
                }
            };

            var (description, error) = await GetCarbonDescriptionAsync(tx);

            Assert.IsNull(error);
            StringAssert.Contains("• level: 7", description);
            StringAssert.Contains("• name: Dynamic test token", description);
            StringAssert.DoesNotContain("unsupported", description);
        }

        // Builds the Token.UpdateTokenMetadata call a dApp sends to change the metadata of the token
        // with this carbon id.
        private static TxMsg TokenMetadataUpdate(ulong tokenId, params VmNamedDynamicVariable[] fields)
        {
            return new TxMsg
            {
                type = TxTypes.Call,
                gasFrom = Bytes32From(1),
                payload = new SmallString("test"),
                msg = new TxMsgCall
                {
                    moduleId = (uint)ModuleId.Token,
                    methodId = (uint)TokenContract_Methods.UpdateTokenMetadata,
                    args = CarbonBlob.Serialize(new UpdateTokenMetadataArgs
                    {
                        tokenId = tokenId,
                        metadata = new VmDynamicStruct { fields = fields }
                    })
                }
            };
        }

        [Test]
        public async Task GetCarbonDescriptionAsync_DescribesTheContractSealOfAToken()
        {
            // A dApp seals a token with Token.UpdateTokenMetadata carrying `_sealed_c` = 1. The seal
            // cannot be removed, so the prompt names the token and says so in plain words, in place
            // of the bare method name and the chain's own key.
            var seal = TokenMetadataUpdate(11, new VmNamedDynamicVariable { name = new SmallString("_sealed_c"), value = new VmDynamicVariable(1L) });

            var (description, error) = await GetCarbonDescriptionAsync(seal);

            Assert.IsNull(error);
            StringAssert.Contains("★ Change the metadata of token GHOST", description);
            StringAssert.Contains("This seals GHOST against contracts.", description);
            StringAssert.Contains("The seal cannot be removed.", description);
            StringAssert.DoesNotContain("_sealed_c", description);
            StringAssert.DoesNotContain("Token module:", description);
        }

        [Test]
        public async Task GetCarbonDescriptionAsync_ListsTheFieldsAMetadataUpdateSetsOrRemoves()
        {
            // The chain merges an update into the stored metadata, and an empty Array_Dynamic removes
            // its field. The prompt lists the new value of each field it sets and names each field it
            // removes.
            var update = TokenMetadataUpdate(
                11,
                new VmNamedDynamicVariable { name = new SmallString("description"), value = new VmDynamicVariable("A new description") },
                new VmNamedDynamicVariable { name = new SmallString("website"), value = new VmDynamicVariable { type = VmType.Array_Dynamic, data = Array.Empty<VmDynamicVariable>() } });

            var (description, error) = await GetCarbonDescriptionAsync(update);

            Assert.IsNull(error);
            StringAssert.Contains("★ Change the metadata of token GHOST", description);
            StringAssert.Contains("• description: A new description", description);
            StringAssert.Contains("• website: removed", description);
            StringAssert.DoesNotContain("unsupported", description);
        }

        [Test]
        public async Task GetCarbonDescriptionAsync_ShowsTheArraysAndStructsOfTokenMetadata()
        {
            // Token metadata can hold arrays and structs: the token deployment frontend writes arrays
            // of strings, bytes and integers, and the chain's inflation field is an array of structs.
            // The prompt shows each value the way the NFT screen shows a VM value: [items] for an
            // array, {name: value} for a struct. The SDK sorts the fields of a struct by name when it
            // reads them. A non-empty Array_Dynamic sets its field, so it is shown as a value.
            var update = TokenMetadataUpdate(
                11,
                new VmNamedDynamicVariable { name = new SmallString("tags"), value = new VmDynamicVariable { type = VmType.Array_String, data = new[] { "art", "music" } } },
                new VmNamedDynamicVariable { name = new SmallString("levels"), value = new VmDynamicVariable { type = VmType.Array_Int64, data = new long[] { 1, 2, 3 } } },
                new VmNamedDynamicVariable
                {
                    name = new SmallString("rate"),
                    value = new VmDynamicVariable
                    {
                        type = VmType.Struct,
                        data = new VmDynamicStruct
                        {
                            fields = new[]
                            {
                                new VmNamedDynamicVariable { name = new SmallString("mul"), value = new VmDynamicVariable(25L) },
                                new VmNamedDynamicVariable { name = new SmallString("div"), value = new VmDynamicVariable(10000L) }
                            }
                        }
                    }
                },
                new VmNamedDynamicVariable
                {
                    name = new SmallString("steps"),
                    value = new VmDynamicVariable(new VmStructArray
                    {
                        structs = new[]
                        {
                            new VmDynamicStruct { fields = new[] { new VmNamedDynamicVariable { name = new SmallString("at"), value = new VmDynamicVariable(5L) } } },
                            new VmDynamicStruct { fields = new[] { new VmNamedDynamicVariable { name = new SmallString("at"), value = new VmDynamicVariable(9L) } } }
                        }
                    })
                },
                new VmNamedDynamicVariable { name = new SmallString("mixed"), value = new VmDynamicVariable { type = VmType.Array_Dynamic, data = new[] { new VmDynamicVariable(7L), new VmDynamicVariable("seven") } } });

            var (description, error) = await GetCarbonDescriptionAsync(update);

            Assert.IsNull(error);
            StringAssert.Contains("• tags: [art, music]", description);
            StringAssert.Contains("• levels: [1, 2, 3]", description);
            StringAssert.Contains("• rate: {div: 10000, mul: 25}", description);
            StringAssert.Contains("• steps: [{at: 5}, {at: 9}]", description);
            StringAssert.Contains("• mixed: [7, seven]", description);
            StringAssert.DoesNotContain("unsupported", description);
            StringAssert.DoesNotContain("removed", description);
        }

        [Test]
        public async Task GetCarbonDescriptionAsync_SaysThatATokenCreatedSealedStaysSealed()
        {
            // A dApp can seal a token in its CreateToken call. The prompt says that the seal is
            // permanent, as it does for the seal of an existing token.
            var metadata = new VmDynamicStruct
            {
                fields = new[]
                {
                    new VmNamedDynamicVariable { name = new SmallString("_sealed_c"), value = new VmDynamicVariable(1L) },
                    new VmNamedDynamicVariable { name = new SmallString("name"), value = new VmDynamicVariable("Sealed test token") }
                }
            };
            var create = new TxMsg
            {
                type = TxTypes.Call,
                gasFrom = Bytes32From(1),
                payload = new SmallString("test"),
                msg = new TxMsgCall
                {
                    moduleId = (uint)ModuleId.Token,
                    methodId = (uint)TokenContract_Methods.CreateToken,
                    args = CarbonBlob.Serialize(new TokenInfo
                    {
                        maxSupply = new IntX(1000),
                        flags = TokenFlags.None,
                        decimals = 0,
                        owner = Bytes32From(1),
                        symbol = new SmallString("SEALTEST"),
                        metadata = CarbonBlob.Serialize(metadata)
                    })
                }
            };

            var (description, error) = await GetCarbonDescriptionAsync(create);

            Assert.IsNull(error);
            StringAssert.Contains("This seals SEALTEST against contracts.", description);
            StringAssert.Contains("• name: Sealed test token", description);
            StringAssert.DoesNotContain("_sealed_c", description);
        }
    }
}
