using System;
using System.Collections.ObjectModel;
using Newtonsoft.Json;
using System.ComponentModel;
using _1RM.Service;
using _1RM.Service.Cloudflared;
using Shawn.Utils;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.StartPanel;

namespace _1RM.Model.Protocol.Base
{
    public abstract class ProtocolBaseWithAddressPort : ProtocolBase
    {
        protected ProtocolBaseWithAddressPort(string protocol, string classVersion, string protocolDisplayName) : base(protocol, classVersion, protocolDisplayName)
        {
        }

        #region Conn

        public const string MACRO_HOST_NAME = "%1RM_HOSTNAME%";
        private string _address = "";
        [OtherName(Name = "1RM_HOSTNAME")]
        public string Address
        {
            get => _address;
            set
            {
                var old = _address;
                if (SetAndNotifyIfChanged(ref _address, value))
                {
                    if (string.IsNullOrEmpty(DisplayName) || DisplayName == old)
                    {
                        DisplayName = value;
                    }
                    RaisePropertyChanged(nameof(SubTitle));
                }
            }
        }

        public int GetPort()
        {
            if (int.TryParse(Port, out var p))
                return p;
            return 1;
        }

        public const string MACRO_PORT = "%1RM_PORT%";
        private string _port = "3389";
        [OtherName(Name = "1RM_PORT")]
        public string Port
        {
            get => _port;
            set
            {
                if (SetAndNotifyIfChanged(ref _port, value))
                    RaisePropertyChanged(nameof(SubTitle));
            }
        }

        protected override string GetSubTitle()
        {
            if (UseCloudflareTunnel == true)
            {
                var cfHost = GetNormalizedCloudflareHostname();
                if (!string.IsNullOrWhiteSpace(cfHost))
                {
                    return $"cf://{cfHost}";
                }
            }
            return $"{Address}:{Port}";
        }

        #region Cloudflare Tunnel

        private bool? _useCloudflareTunnel = false;
        [DefaultValue(false)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate, NullValueHandling = NullValueHandling.Ignore)]
        public bool? UseCloudflareTunnel
        {
            get => _useCloudflareTunnel;
            set
            {
                if (SetAndNotifyIfChanged(ref _useCloudflareTunnel, value))
                {
                    if (value == true && string.IsNullOrWhiteSpace(_cloudflareHostname) && !string.IsNullOrWhiteSpace(Address))
                    {
                        CloudflareHostname = Address;
                    }
                    RaisePropertyChanged(nameof(SubTitle));
                    RaisePropertyChanged(nameof(Address));
                    RaisePropertyChanged(nameof(CloudflareHostname));
                }
            }
        }

        private string _cloudflareHostname = "";
        public string CloudflareHostname
        {
            get => _cloudflareHostname;
            set
            {
                var oldNormalized = CloudflaredTunnelHelper.NormalizeHostname(_cloudflareHostname);
                if (SetAndNotifyIfChanged(ref _cloudflareHostname, value))
                {
                    var normalized = CloudflaredTunnelHelper.NormalizeHostname(value);
                    if (string.IsNullOrEmpty(DisplayName) || DisplayName == oldNormalized || DisplayName == _cloudflareHostname)
                    {
                        if (!string.IsNullOrEmpty(normalized))
                        {
                            DisplayName = normalized;
                        }
                    }
                    RaisePropertyChanged(nameof(SubTitle));
                    RaisePropertyChanged(nameof(Address));
                }
            }
        }

        private string _cloudflareServiceTokenId = "";
        public string CloudflareServiceTokenId
        {
            get => _cloudflareServiceTokenId;
            set => SetAndNotifyIfChanged(ref _cloudflareServiceTokenId, value);
        }

        private string _cloudflareServiceTokenSecret = "";
        public string CloudflareServiceTokenSecret
        {
            get => _cloudflareServiceTokenSecret;
            set => SetAndNotifyIfChanged(ref _cloudflareServiceTokenSecret, value);
        }

        [JsonIgnore]
        public string? ActiveTunnelId { get; set; }

        [JsonIgnore]
        public string? ActiveWarpForwarderId { get; set; }

        [JsonIgnore]
        public string? WarpTargetAddress { get; set; }

        [JsonIgnore]
        public string? WarpTargetPort { get; set; }

        [JsonIgnore]
        public bool CanUseCloudflareTunnel => ShowCloudflareTunnelInput();

        public virtual bool ShowCloudflareTunnelInput()
        {
            return false;
        }

        public string GetNormalizedCloudflareHostname()
        {
            return CloudflaredTunnelHelper.NormalizeHostname(CloudflareHostname, Address);
        }

        #endregion Cloudflare Tunnel


        private ObservableCollection<Credential>? _alternateCredentials = new ObservableCollection<Credential>();
        public ObservableCollection<Credential> AlternateCredentials
        {
            get => _alternateCredentials ??= new ObservableCollection<Credential>();
            set => SetAndNotifyIfChanged(ref _alternateCredentials, value);
        }


        private bool? _isPingBeforeConnect = true;
        [DefaultValue(true)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate, NullValueHandling = NullValueHandling.Ignore)]
        public bool? IsPingBeforeConnect
        {
            get => _isPingBeforeConnect;
            set => SetAndNotifyIfChanged(ref _isPingBeforeConnect, value);
        }


        private bool? _isAutoAlternateAddressSwitching = true;
        [DefaultValue(true)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate, NullValueHandling = NullValueHandling.Ignore)]
        public bool? IsAutoAlternateAddressSwitching
        {
            get => _isAutoAlternateAddressSwitching;
            set => SetAndNotifyIfChanged(ref _isAutoAlternateAddressSwitching, value);
        }

        public virtual Credential GetCredential()
        {
            var c = new Credential()
            {
                Address = Address,
                Port = Port,
            };
            return c;
        }

        public virtual void SetCredential(in Credential credential, bool ignoreEmptyString)
        {
            if (!ignoreEmptyString || !string.IsNullOrEmpty(credential.Address))
            {
                Address = credential.Address;
            }

            if (!ignoreEmptyString || !string.IsNullOrEmpty(credential.Port))
            {
                Port = credential.Port;
            }
        }

        #endregion Conn


        /// <summary>
        /// return true if show address input
        /// </summary>
        public virtual bool ShowAddressInput()
        {
            return true;
        }

        /// <summary>
        /// return true if show port input
        /// </summary>
        public virtual bool ShowPortInput()
        {
            return true;
        }

        /// <summary>
        /// build the id for host, TODO: DO WE STILL NEED BOTH ConnectionId and SESSIONID?
        /// </summary>
        /// <returns></returns>
        public override string BuildConnectionId()
        {
            if (UseCloudflareTunnel == true)
            {
                var cfHost = GetNormalizedCloudflareHostname();
                return $"{Id}_cf://{cfHost}";
            }
            return $"{Id}_{Address}:{Port}";
        }

        #region IDataErrorInfo
        [JsonIgnore]
        public override string this[string columnName]
        {
            get
            {
                switch (columnName)
                {
                    case nameof(Address):
                        {
                            if (UseCloudflareTunnel == true && !string.IsNullOrWhiteSpace(GetNormalizedCloudflareHostname()))
                            {
                                return "";
                            }
                            if (this.ShowAddressInput() && string.IsNullOrWhiteSpace(Address))
                            {
                                return IoC.Translate(LanguageService.CAN_NOT_BE_EMPTY);
                            }
                            break;
                        }
                    case nameof(CloudflareHostname):
                        {
                            if (UseCloudflareTunnel == true)
                            {
                                var normalized = GetNormalizedCloudflareHostname();
                                if (string.IsNullOrWhiteSpace(normalized))
                                {
                                    return IoC.Translate(LanguageService.CAN_NOT_BE_EMPTY);
                                }
                                if (!CloudflaredTunnelHelper.IsValidHostname(normalized))
                                {
                                    return "Invalid Cloudflare hostname or URL";
                                }
                            }
                            break;
                        }
                    case nameof(Port):
                        {
                            if (this.ShowPortInput())
                            {
                                if (string.IsNullOrWhiteSpace(Port))
                                    return IoC.Translate(LanguageService.CAN_NOT_BE_EMPTY);
                                if (!long.TryParse(Port, out _) && Port != ServerEditorDifferentOptions)
                                    return IoC.Translate("Not a number");
                            }
                            break;
                        }
                    default:
                        return base[columnName];
                }
                return "";
            }
        }
        #endregion
    }
}