#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TranslatorLibrary.LLM
{
    public class LlmProfileManager
    {
        private readonly string _filePath;
        private Dictionary<string, LlmConfig> _profiles = new Dictionary<string, LlmConfig>();
        private string _activeProfileName = "";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private static LlmProfileManager? _shared;
        public static LlmProfileManager Shared
        {
            get
            {
                if (_shared == null)
                {
                    var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "LlmProfiles.json");
                    _shared = new LlmProfileManager(path);
                    _shared.Load();
                }
                return _shared;
            }
        }

        public IReadOnlyDictionary<string, LlmConfig> Profiles => _profiles;
        public string ActiveProfileName => _activeProfileName;
        public LlmConfig ActiveProfile =>
            !string.IsNullOrEmpty(_activeProfileName) && _profiles.TryGetValue(_activeProfileName, out var p)
                ? p
                : _profiles.Values.First();

        public event Action? ProfilesChanged;
        public event Action? ActiveProfileChanged;

        public LlmProfileManager(string filePath)
        {
            _filePath = filePath;
        }

        public void Load()
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    var json = File.ReadAllText(_filePath);
                    var data = JsonSerializer.Deserialize<ProfileStore>(json, JsonOptions);
                    if (data != null)
                    {
                        _profiles = data.Profiles ?? new Dictionary<string, LlmConfig>();
                        _activeProfileName = data.ActiveProfile ?? "";
                    }
                }
            }
            catch
            {
                _profiles = new Dictionary<string, LlmConfig>();
                _activeProfileName = "";
            }

            if (_profiles.Count == 0)
            {
                _profiles["默认配置"] = new LlmConfig();
                _activeProfileName = "默认配置";
            }

            if (!_profiles.ContainsKey(_activeProfileName))
                _activeProfileName = _profiles.Keys.First();
        }

        public void Save()
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var data = new ProfileStore
            {
                ActiveProfile = _activeProfileName,
                Profiles = _profiles
            };
            File.WriteAllText(_filePath, JsonSerializer.Serialize(data, JsonOptions));
        }

        public void AddOrUpdate(string name, LlmConfig config)
        {
            _profiles[name] = config;
            Save();
            ProfilesChanged?.Invoke();
        }

        public bool Delete(string name)
        {
            if (!_profiles.ContainsKey(name) || _profiles.Count <= 1)
                return false;

            _profiles.Remove(name);
            if (_activeProfileName == name)
                _activeProfileName = _profiles.Keys.First();

            Save();
            ProfilesChanged?.Invoke();
            return true;
        }

        public bool Rename(string oldName, string newName)
        {
            if (string.IsNullOrWhiteSpace(newName) || !_profiles.ContainsKey(oldName) || _profiles.ContainsKey(newName))
                return false;

            var config = _profiles[oldName];
            _profiles.Remove(oldName);
            _profiles[newName] = config;

            if (_activeProfileName == oldName)
                _activeProfileName = newName;

            Save();
            ProfilesChanged?.Invoke();
            return true;
        }

        public void SetActive(string name)
        {
            if (_profiles.ContainsKey(name) && _activeProfileName != name)
            {
                _activeProfileName = name;
                Save();
                ActiveProfileChanged?.Invoke();
            }
        }

        public bool Duplicate(string sourceName, string newName)
        {
            if (string.IsNullOrWhiteSpace(newName) || !_profiles.TryGetValue(sourceName, out var config) || _profiles.ContainsKey(newName))
                return false;

            _profiles[newName] = config.Clone();
            Save();
            ProfilesChanged?.Invoke();
            return true;
        }

        public List<string> GetProfileNames() => _profiles.Keys.ToList();

        private class ProfileStore
        {
            public string ActiveProfile { get; set; } = "";
            public Dictionary<string, LlmConfig> Profiles { get; set; } = new Dictionary<string, LlmConfig>();
        }
    }
}
