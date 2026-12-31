using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace PCRCaculator
{
    public static class SaveManager
    {
        private static Dictionary<string, string> objDict;

        private static string desktopPath => MainManager.GetSaveDataPath() + "/../../存档.json";
        private static string path
        {
            get
            {
#if PLATFORM_ANDROID || (UNITY_STANDALONE_OSX && !UNITY_EDITOR)
                return Application.persistentDataPath + "/存档.json";
#else
                return desktopPath;
#endif
            }
        }

        private static void LoadAll()
        {
            try
            {
                string source = path;
#if UNITY_STANDALONE_OSX && !UNITY_EDITOR
                // The signed app bundle is read-only; use its save only if there is no per-user save.
                if (!File.Exists(source)) source = desktopPath;
#endif
                objDict = JsonConvert.DeserializeObject<Dictionary<string, string>>(
                    File.ReadAllText(source));
            }
            catch (Exception e)
            {
                objDict = new Dictionary<string, string>();
            }
        }

        private static void SaveAll()
        {
            File.WriteAllText(path, JsonConvert.SerializeObject(objDict));
        }

        public static T Load<T>()
        {
            if (objDict == null) LoadAll();
            return JsonConvert.DeserializeObject<T>(objDict[typeof(T).FullName ?? nameof(T)]);
        }

        internal static void SaveAtomically<T>(T value)
        {
            if (objDict == null) LoadAll();
            var snapshot = new Dictionary<string, string>(objDict);
            snapshot[typeof(T).FullName ?? nameof(T)] = JsonConvert.SerializeObject(value);
            string target = Path.GetFullPath(path);
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonConvert.SerializeObject(snapshot));
                if (File.Exists(target)) File.Replace(temp, target, null); else File.Move(temp, target);
                objDict = snapshot;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        public static bool TryLoad<T>(out T value)
        {
            if (objDict == null) LoadAll();
            if (objDict != null && objDict.TryGetValue(typeof(T).FullName ?? nameof(T), out string json))
            {
                try
                {
                    value = JsonConvert.DeserializeObject<T>(json);
                    return value != null;
                }
                catch
                {
                    value = default;
                    return false;
                }
            }

            value = default;
            return false;
        }

        public static void Save<T>(T t)
        {
            if (objDict == null) LoadAll();
            objDict[typeof(T).FullName ?? nameof(T)] = JsonConvert.SerializeObject(t);
            SaveAll();
        }

        public static void SaveTogether<TFirst, TSecond>(TFirst first, TSecond second)
        {
            if (objDict == null) LoadAll();

            string firstJson = JsonConvert.SerializeObject(first);
            string secondJson = JsonConvert.SerializeObject(second);
            objDict[typeof(TFirst).FullName ?? nameof(TFirst)] = firstJson;
            objDict[typeof(TSecond).FullName ?? nameof(TSecond)] = secondJson;
            SaveAll();
        }
    }
}