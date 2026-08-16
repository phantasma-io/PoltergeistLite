using System;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace Poltergeist.Build
{
    public class Info
    {
        private static Info _instance;
        public static Info Instance
        {
            get
            {
                if (_instance == null)
                {
                    _instance = new Info();
                }

                return _instance;
            }
        }

        public DateTime BuildTime { get; private set; }

        protected Info()
        {
            byte[] ByteInfo = this.ReadStreamingAsset("BuildInfo");

            // file does not exists. set defaults!
            if (ByteInfo.Length == 0)
            {
                BuildTime = DateTime.UtcNow;

                return;
            }
            // else, read the infos from file

            using (BinaryReader Reader = new BinaryReader(new MemoryStream(ByteInfo, false)))
            {
                BuildTime = DateTime.FromBinary(Reader.ReadInt64());
            }
        }

        public byte[] ReadStreamingAsset(string path)
        {
            string filePath = Path.Combine(Application.streamingAssetsPath, path);

            if (Application.platform != RuntimePlatform.Android)
            {
                // On every platform except Android, StreamingAssets is an ordinary folder. The file
                // is read directly, instead of keeping the main thread busy waiting for a
                // UnityWebRequest.
                try
                {
                    return File.Exists(filePath) ? File.ReadAllBytes(filePath) : Array.Empty<byte>();
                }
                catch (Exception)
                {
                    return Array.Empty<byte>();
                }
            }

            // On Android, StreamingAssets sit inside the APK and can only be read through
            // UnityWebRequest. The wait here blocks on purpose. BuildTime is needed before the first
            // scene runs, and the file is a few bytes, so the wait lasts about a millisecond.
            UnityWebRequest fileContent = UnityWebRequest.Get(filePath);
            fileContent.SendWebRequest();
            while (!fileContent.isDone) { }

            return fileContent.downloadHandler.data ?? Array.Empty<byte>();
        }
    }

#if UNITY_EDITOR
    public class AndroidBuildPrepartion : UnityEditor.Build.IPreprocessBuildWithReport
    {
        public int callbackOrder { get { return 0; } }

        public void OnPreprocessBuild(UnityEditor.Build.Reporting.BuildReport report)
        {
            using (BinaryWriter Writer = new BinaryWriter(File.Open("Assets/StreamingAssets/BuildInfo", FileMode.Create)))
            {
                Writer.Write(DateTime.UtcNow.ToBinary());
            }
        }
    }
#endif
}
