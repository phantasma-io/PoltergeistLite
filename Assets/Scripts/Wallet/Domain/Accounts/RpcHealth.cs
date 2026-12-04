using System.Collections.Generic;
using UnityEngine;
using System;
using System.IO;
using System.Linq;
using PhantasmaPhoenix.Cryptography;
using PhantasmaPhoenix.Protocol;
using PhantasmaPhoenix.Core;
using PhantasmaPhoenix.VM;
using Poltergeist.Wallet;
using PhantasmaPhoenix.Core.Extensions;
using Newtonsoft.Json.Linq;
using PhantasmaPhoenix.RPC.Models;
using PhantasmaPhoenix.Unity.Core;
using PhantasmaPhoenix.NFT;
using PhantasmaPhoenix.NFT.Extensions;
using PhantasmaPhoenix.Protocol.Carbon.Blockchain;
using PhantasmaPhoenix.Unity.Core.Logging;
using System.Threading;
using System.Threading.Tasks;
using System.Globalization;
using System.Numerics;

namespace Poltergeist
{
    // Chooses the RPC endpoint for Phantasma, measures how fast the endpoints are, and moves to
    // another one when the current endpoint fails. It was taken out of AccountManager and depends on
    // it through two hooks it is given: reading and writing Settings, and a callback that rebuilds
    // the API clients after the RPC address changes.
    public class RpcHealth
    {
        public bool ReportGetPeersFailure = false;
        public bool ReportAllRpcsUnavailable = false;
        private int rpcNumberPhantasma; // Total number of Phantasma RPCs, received from getpeers.json.
        private int rpcBenchmarkedPhantasma; // Number of Phantasma RPCs which speed already measured.
        public int rpcAvailablePhantasma = 0;

        private class RpcBenchmarkData
        {
            public string Url;
            public bool ConnectionError;
            public TimeSpan ResponseTime;

            public RpcBenchmarkData(string url, bool connectionError, TimeSpan responseTime)
            {
                Url = url;
                ConnectionError = connectionError;
                ResponseTime = responseTime;
            }
        }

        private List<RpcBenchmarkData> rpcResponseTimesPhantasma = new List<RpcBenchmarkData>();

        private readonly Func<Settings> _settingsProvider;
        private readonly Action _updateApis;

        public RpcHealth(Func<Settings> settingsProvider, Action updateApis)
        {
            _settingsProvider = settingsProvider;
            _updateApis = updateApis;
        }

        private Settings Settings => _settingsProvider();
        private void UpdateAPIs() => _updateApis();

        private string GetFastestWorkingRPCURL(out TimeSpan responseTime)
        {
            string fastestRpcUrl = null;

            responseTime = TimeSpan.Zero;

            foreach (var rpcResponseTime in rpcResponseTimesPhantasma)
            {
                if (!rpcResponseTime.ConnectionError && String.IsNullOrEmpty(fastestRpcUrl))
                {
                    // At first just initializing with first working RPC.
                    fastestRpcUrl = rpcResponseTime.Url;
                    responseTime = rpcResponseTime.ResponseTime;
                }
                else if (!rpcResponseTime.ConnectionError && rpcResponseTime.ResponseTime < responseTime)
                {
                    // Faster RPC found, switching.
                    fastestRpcUrl = rpcResponseTime.Url;
                    responseTime = rpcResponseTime.ResponseTime;
                }
            }
            return fastestRpcUrl;
        }

        public void UpdateRPCURL()
        {
            async Task ExecuteAsync()
            {
                if (Settings.nexusKind == NexusKind.Dev_Net)
                {
                    rpcAvailablePhantasma = 1;
                    return;
                }

                if (Settings.nexusKind != NexusKind.Main_Net && Settings.nexusKind != NexusKind.Test_Net)
                {
                    rpcAvailablePhantasma = 1;
                    return; // No need to change RPC, it is set by custom settings.
                }

                string url = Settings.nexusKind == NexusKind.Main_Net
                    ? "https://peers.phantasma.info/mainnet-getpeers.json"
                    : "https://peers.phantasma.info/testnet-getpeers.json";

                rpcBenchmarkedPhantasma = 0;
                rpcResponseTimesPhantasma = new List<RpcBenchmarkData>();

                try
                {
                    var response = await WebClientAsync.GetAsync<JToken>(
                        url,
                        WebClient.DefaultTimeout,
                        NetworkRetryPolicy.Retries,
                        NetworkRetryPolicy.RetryDelay,
                        CancellationToken.None);
                    if (response != null)
                    {
                        rpcNumberPhantasma = response.Count();

                        if (String.IsNullOrEmpty(Settings.phantasmaRPCURL))
                        {
                            var index = ((int)(Time.realtimeSinceStartup * 1000)) % rpcNumberPhantasma;
                            var node = response[index];
                            var result = node.Value<string>("url") + "/rpc";
                            Settings.phantasmaRPCURL = result;
                            Log.Write($"Changed Phantasma RPC url {index} => {result}");
                        }

                        UpdateAPIs();

                        var benchmarkTasks = new List<Task>();
                        foreach (var node in response.Children())
                        {
                            var rpcUrl = node.Value<string>("url") + "/rpc";
                            benchmarkTasks.Add(BenchmarkRpcAsync(rpcUrl));
                        }

                        await Task.WhenAll(benchmarkTasks);

                        if (rpcBenchmarkedPhantasma == rpcNumberPhantasma)
                        {
                            TimeSpan bestTime;
                            string bestRpcUrl = GetFastestWorkingRPCURL(out bestTime);

                            if (String.IsNullOrEmpty(bestRpcUrl))
                            {
                                ReportAllRpcsUnavailable = true;
                                Log.WriteWarning("All Phantasma RPC servers are unavailable. Please check your network connection.");
                            }
                            else
                            {
                                Log.Write($"Fastest Phantasma RPC is {bestRpcUrl}: {bestTime.TotalSeconds:F3} sec.");
                                Settings.phantasmaRPCURL = bestRpcUrl;
                                UpdateAPIs();
                                Settings.SaveOnExit();
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ReportGetPeersFailure = true;
                    Log.Write($"Couldn't retrieve RPCs list using url '{url}', error: " + ex.Message);
                }
            }

            // Starts the refresh without calling itself again, so the thread pool is not used up.
            ExecuteAsync().Forget(ex => Log.WriteWarning(ex.ToString()));
        }

        private async Task BenchmarkRpcAsync(string rpcUrl)
        {
            // The measurement counts the delays of the retries, so that a slow or unreliable
            // endpoint gets a worse score.
            var startedAt = DateTime.UtcNow;
            var remainingRetries = NetworkRetryPolicy.Retries;

            // A node counts as working only when the route the wallet will really call answers.
            // The wallet calls the structured route, see Settings.ToStructuredRpcUrl.
            // A plain GET cannot decide that. The JSON-RPC route accepts POST alone, so a GET gets
            // 405 where the route exists and 404 where it does not, and WebClient.Ping counts any
            // HTTP status as a success. A node that has not been updated yet would then score as the
            // fastest healthy peer, be written into the settings, and fail on every call after that.
            // getNexus is the cheapest real call. It takes no parameters and answers with two
            // fields. Where the route is missing it fails as a web request error, and that is what
            // marks the node unavailable below.
            var probe = new PhantasmaAPI(rpcUrl.ToStructuredRpcUrl());

            try
            {
                while (true)
                {
                    try
                    {
                        await AsyncPhantasma.FromApi<NexusResult>(
                            (onSuccess, onError) => probe.GetNexus(onSuccess, onError),
                            CancellationToken.None);

                        var totalTime = DateTime.UtcNow - startedAt;
                        lock (rpcResponseTimesPhantasma)
                        {
                            rpcResponseTimesPhantasma.Add(new RpcBenchmarkData(rpcUrl, false, totalTime));
                        }

                        Interlocked.Increment(ref rpcAvailablePhantasma);
                        break;
                    }
                    catch (PhantasmaRequestException ex) when (ex.ErrorType == EPHANTASMA_SDK_ERROR_TYPE.WEB_REQUEST_ERROR && remainingRetries > 0)
                    {
                        remainingRetries--;
                        if (NetworkRetryPolicy.RetryDelay > TimeSpan.Zero)
                        {
                            await Task.Delay(NetworkRetryPolicy.RetryDelay);
                        }
                    }
                }
            }
            catch (PhantasmaRequestException ex)
            {
                Log.Write("RPC probe error: " + ex.Message);

                lock (rpcResponseTimesPhantasma)
                {
                    rpcResponseTimesPhantasma.Add(new RpcBenchmarkData(rpcUrl, true, new TimeSpan()));
                }
            }
            finally
            {
                Interlocked.Increment(ref rpcBenchmarkedPhantasma);
            }
        }
        internal void RotateRpcOnWebError(PhantasmaRequestException ex)
        {
            if (ex.ErrorType == EPHANTASMA_SDK_ERROR_TYPE.WEB_REQUEST_ERROR)
            {
                ChangeFaultyRPCURL(PlatformKind.Phantasma);
            }
        }

        public void ChangeFaultyRPCURL(PlatformKind platformKind)
        {
            // Moving to another endpoint needs the measured list of peers, and only mainnet builds
            // have one. The old condition also carried a clause about BSC that could never be true,
            // because it asked nexusKind to be Main_Net and not to be Main_Net at the same time.
            if (Settings.nexusKind != NexusKind.Main_Net)
            {
                return;
            }

            if (platformKind == PlatformKind.Phantasma)
            {
                Log.Write($"Changing faulty Phantasma RPC {Settings.phantasmaRPCURL}.");

                // Now we have one less working RPC.
                if (rpcAvailablePhantasma > 0)
                    rpcAvailablePhantasma--;

                // Marking faulty RPC.
                var currentRpc = rpcResponseTimesPhantasma.Find(x => x.Url == Settings.phantasmaRPCURL);
                if (currentRpc != null)
                    currentRpc.ConnectionError = true;

                // Switching to working RPC.
                TimeSpan bestTime;
                string bestRpcUrl = GetFastestWorkingRPCURL(out bestTime);

                if (String.IsNullOrEmpty(bestRpcUrl))
                {
                    ReportAllRpcsUnavailable = true;
                    Log.WriteWarning("All Phantasma RPC servers are unavailable. Please check your network connection.");
                }
                else
                {
                    Log.Write($"Next fastest Phantasma RPC is {bestRpcUrl}: {bestTime.TotalSeconds:F3} sec.");
                    Settings.phantasmaRPCURL = bestRpcUrl;
                    UpdateAPIs();
                }
            }
        }
    }
}
