using NINA.Astrometry;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Core.Utility.Notification;
using NINA.Core.Utility.WindowService;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Interfaces.ViewModel;
using NINA.Equipment.Model;
using NINA.PlateSolving;
using NINA.PlateSolving.Interfaces;
using NINA.Profile.Interfaces;
using NINA.Sequencer.SequenceItem;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.ViewModel;
using Nito.AsyncEx;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using NINA.Plugin.Interfaces;
using System.Reflection;
using Newtonsoft.Json;

namespace NINA.Plugins.PolarAlignment.Dockables {
    [Export(typeof(IDockableVM))]
    public class DockablePolarAlignmentVM : DockableVM , ICameraConsumer, ISubscriber {
        private IApplicationStatusMediator applicationStatusMediator;
        private ICameraMediator cameraMediator;
        private IWeatherDataMediator weatherDataMediator;
        private readonly IGuiderMediator guiderMediator;
        private CancellationTokenSource executeCTS;
        private readonly IMessageBroker messageBroker;
        // Meridian: 1 while ExecuteCommand's Execute has not fully returned (including the tracking cleanup)
        private int executeRunning;
        // Meridian: a broker start kicked off and not yet reached ExecuteCommand (Stopwatch timestamp; 0 = none)
        private long brokerStartKickedAt;
        private readonly object brokerStartLock = new object();
        // Meridian: Stopwatch timestamp of the last stop message (any kind)
        private long lastStopStamp;

        private bool BrokerStartPending() {
            var kicked = Interlocked.Read(ref brokerStartKickedAt);
            return kicked != 0 && Stopwatch.GetTimestamp() - kicked < 5 * Stopwatch.Frequency;
        }
        private const string StartAlignmentTopic = $"{nameof(PolarAlignmentPlugin)}_{nameof(DockablePolarAlignmentVM)}_StartAlignment";
        private const string StopAlignmentTopic = $"{nameof(PolarAlignmentPlugin)}_{nameof(DockablePolarAlignmentVM)}_StopAlignment";

        [ImportingConstructor]
        public DockablePolarAlignmentVM(IProfileService profileService,
                                        IApplicationStatusMediator applicationStatusMediator,
                                        ICameraMediator cameraMediator,
                                        IImagingMediator imagingMediator,
                                        IFilterWheelMediator fwMediator,
                                        ITelescopeMediator telescopeMediator,
                                        IDomeMediator domeMediator,
                                        IPlateSolverFactory plateSolveFactory,
                                        IWeatherDataMediator weatherDataMediator,
                                        IMessageBroker messageBroker,
                                        IGuiderMediator guiderMediator) : base(profileService) {
            Title = "Three Point Polar Alignment";
            OptionsExpanded = true;
            var dict = new ResourceDictionary();
            dict.Source = new Uri("NINA.Plugins.PolarAlignment;component/Options.xaml", UriKind.RelativeOrAbsolute);
            ImageGeometry = (System.Windows.Media.GeometryGroup)dict["ThreePointsSVG"];
            ImageGeometry.Freeze();

            this.profileService = profileService;
            this.applicationStatusMediator = applicationStatusMediator;
            this.cameraMediator = cameraMediator;
            this.weatherDataMediator = weatherDataMediator;
            this.guiderMediator = guiderMediator;

            this.PolarAlignment = new Instructions.PolarAlignment(profileService, cameraMediator, imagingMediator, fwMediator, telescopeMediator, plateSolveFactory, domeMediator, weatherDataMediator, new DummyService(), messageBroker, guiderMediator);

            this.messageBroker = messageBroker;

            ExecuteCommand = new AsyncCommand<bool>(
                async () => {
                    // Meridian: one run at a time; a cancelled run may still be ending (up to ~20 s)
                    var claimed = Interlocked.CompareExchange(ref executeRunning, 1, 0) == 0;
                    // A broker start has now reached its run (or was refused here): no longer pending
                    var kickedAt = Interlocked.Exchange(ref brokerStartKickedAt, 0);
                    if (!claimed) {
                        await RefuseStart();
                        return false;
                    }
                    try {
                        // A stop message that came after this broker start was sent but before its run exists would
                        // otherwise cancel nothing: the run does not start.
                        if (kickedAt != 0 && Interlocked.Read(ref lastStopStamp) >= kickedAt) {
                            Logger.Warning("TPPA start dropped: a stop message arrived before the run began (Meridian patch)");
                            return false;
                        }
                        // Before the cancel source exists: an emergency stop from now on counts for this run
                        PolarAlignment.MarkRunStarting();
                        using (executeCTS = new CancellationTokenSource()) {
                            return await Execute(new Progress<ApplicationStatus>(p => Status = p), executeCTS.Token);
                        }
                    } finally {
                        Volatile.Write(ref executeRunning, 0);
                    }
                },
                (object o) => { return ((PolarAlignment as Instructions.PolarAlignment).Validate() && cameraMediator.IsFreeToCapture(this)); });

            PauseCommand = new RelayCommand(Pause, (object o) => !PolarAlignment.IsPausing);
            ResumeCommand = new RelayCommand(Resume);
            CancelExecuteCommand = new RelayCommand((object o) => { try { executeCTS?.Cancel(); } catch (Exception) { } });
            
            messageBroker.Subscribe(StartAlignmentTopic, this);
            messageBroker.Subscribe(StopAlignmentTopic, this);
        }
        

        private void Pause(object obj) {
            PolarAlignment.Pause();
        }

        private void Resume(object obj) {
            PolarAlignment.Resume();
        }

        public PolarAlignment.Instructions.PolarAlignment PolarAlignment { get; }

        private ApplicationStatus _status;

        public ApplicationStatus Status {
            get {
                return _status;
            }
            set {
                _status = value;
                if (string.IsNullOrWhiteSpace(_status.Source)) {
                    _status.Source = "TPPA";
                }

                RaisePropertyChanged();

                applicationStatusMediator.StatusUpdate(_status);
            }
        }

        public IAsyncCommand ExecuteCommand { get; }
        public ICommand PauseCommand { get; }
        public ICommand ResumeCommand { get; }
        public ICommand CancelExecuteCommand { get; }

        public override bool IsTool { get; } = true;

        private bool optionsExpanded;
        public bool OptionsExpanded {
            get => optionsExpanded;
            set {
                optionsExpanded = value;
                RaisePropertyChanged();
            }
        }
        private ApplicationStatus GetStatus(string status) {
            return new ApplicationStatus { Source = "TPPA", Status = status };
        }

        public async Task<bool> Execute(IProgress<ApplicationStatus> bridgeProgress, CancellationToken token) {
            try {
                OptionsExpanded = false;
                cameraMediator.RegisterCaptureBlock(this);
                PolarAlignment.ResetProgress();
                using (var localCTS = CancellationTokenSource.CreateLinkedTokenSource(token)) {
                    await PolarAlignment.Run(bridgeProgress, localCTS.Token);
                }
            } catch (OperationCanceledException) {
            } catch (Exception ex) {
                Logger.Error(ex);
                Notification.ShowError(ex.Message);
            } finally {
                OptionsExpanded = true;
                cameraMediator.ReleaseCaptureBlock(this);
                bridgeProgress?.Report(GetStatus(string.Empty));
                // The error panel keeps the values of the finished run: the last measurement is the one
                // that confirmed the tolerance, and it must stay readable until the next Start. Start
                // replaces the view model itself (Instructions.PolarAlignment.Execute), which is what
                // clears the panel - so nothing may reset it here.
            }
            return false;
        }

        public void UpdateDeviceInfo(CameraInfo deviceInfo) {
        }

        public void Dispose() {
        }

        public class DummyService : IWindowService {
            protected Dispatcher dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
            public event EventHandler OnDialogResultChanged;
            public event EventHandler OnClosed;

            public Task Close() {
                return Task.CompletedTask;
            }

            public void DelayedClose(TimeSpan t) {
            }

            public void Show(object content, string title = "", ResizeMode resizeMode = ResizeMode.NoResize, WindowStyle windowStyle = WindowStyle.None) {
            }

            public IDispatcherOperationWrapper ShowDialog(object content, string title = "", ResizeMode resizeMode = ResizeMode.NoResize, WindowStyle windowStyle = WindowStyle.None, ICommand closeCommand = null) {
                return new DispatcherOperationWrapper(dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => { })));
            }
        }

        public async Task OnMessageReceived(IMessage message) {
            if (message.Topic == StartAlignmentTopic) {
                try {
                  // Meridian: check, set the settings and kick the run off as one step, so that two start messages
                  // close together cannot both pass the check; refuse before touching the settings of a run that is
                  // still going or ending, or of a start kicked off less than 5 s ago whose run has not begun yet.
                  var refused = false;
                  lock (brokerStartLock) {
                    if (Volatile.Read(ref executeRunning) != 0 || BrokerStartPending()) {
                        refused = true;
                    } else {
                    try {
                        Logger.Info($"Received message to start polar alignment. {JsonConvert.SerializeObject(message.Content)}");
                    } catch (Exception) {
                        Logger.Info($"Received message to start polar alignment.");
                    }

                    //ManualMode
                    if(TryGetValue<bool>(message.Content, nameof(PolarAlignment.ManualMode), out var manualMode)) {
                        PolarAlignment.ManualMode = manualMode;
                    }
                    //TargetDistance
                    if (TryGetValue<int>(message.Content, nameof(PolarAlignment.TargetDistance), out var targetDistance)) {
                        PolarAlignment.TargetDistance = targetDistance;
                    }
                    //MoveRate
                    if (TryGetValue<int>(message.Content, nameof(PolarAlignment.MoveRate), out var moveRate)) {
                        PolarAlignment.MoveRate = moveRate;
                    }
                    //EastDirection
                    if (TryGetValue<bool>(message.Content, nameof(PolarAlignment.EastDirection), out var eastDirection)) {
                        PolarAlignment.EastDirection = eastDirection;
                    }
                    //StartFromCurrentPosition
                    if (TryGetValue<bool>(message.Content, nameof(PolarAlignment.StartFromCurrentPosition), out var startFromCurrentPosition)) {
                        PolarAlignment.StartFromCurrentPosition = startFromCurrentPosition;
                    }
                    //Coordinates
                    if (TryGetValue<int>(message.Content, nameof(PolarAlignment.Coordinates.AltDegrees), out var altDegrees)) {
                        PolarAlignment.Coordinates.AltDegrees = altDegrees;
                    }
                    if (TryGetValue<int>(message.Content, nameof(PolarAlignment.Coordinates.AltMinutes), out var altMinutes)) {
                        PolarAlignment.Coordinates.AltMinutes = altMinutes;
                    }
                    if (TryGetValue<double>(message.Content, nameof(PolarAlignment.Coordinates.AltSeconds), out var altSeconds)) {
                        PolarAlignment.Coordinates.AltSeconds = altSeconds;
                    }
                    if (TryGetValue<int>(message.Content, nameof(PolarAlignment.Coordinates.AzDegrees), out var azDegrees)) {
                        PolarAlignment.Coordinates.AzDegrees = azDegrees;
                    }
                    if (TryGetValue<int>(message.Content, nameof(PolarAlignment.Coordinates.AzMinutes), out var azMinutes)) {
                        PolarAlignment.Coordinates.AzMinutes = azMinutes;
                    }
                    if (TryGetValue<double>(message.Content, nameof(PolarAlignment.Coordinates.AzSeconds), out var azSeconds)) {
                        PolarAlignment.Coordinates.AzSeconds = azSeconds;
                    }
                    //AlignmentTolerance
                    if (TryGetValue<double>(message.Content, nameof(PolarAlignment.AlignmentTolerance), out var alignmentTolerance)) {
                        PolarAlignment.AlignmentTolerance = alignmentTolerance;
                    }
                    //Filter
                    if (TryGetValue<string>(message.Content, nameof(PolarAlignment.Filter), out var filterName)) {
                        var filter = profileService.ActiveProfile.FilterWheelSettings.FilterWheelFilters.FirstOrDefault(x => x.Name == filterName);
                        if (filter != null) {
                            PolarAlignment.Filter = filter;
                        }                        
                    }
                    //ExposureTime
                    if (TryGetValue<double>(message.Content, nameof(PolarAlignment.ExposureTime), out var exposureTime)) {
                        PolarAlignment.ExposureTime = exposureTime;
                    }
                    //Binning
                    if (TryGetValue<short>(message.Content, nameof(PolarAlignment.Binning), out var binning)) {
                        PolarAlignment.Binning = new BinningMode(binning, binning);
                    }
                    //Gain
                    if (TryGetValue<int>(message.Content, nameof(PolarAlignment.Gain), out var gain)) {
                        PolarAlignment.Gain = gain;
                    }
                    //Offset
                    if (TryGetValue<int>(message.Content, nameof(PolarAlignment.Offset), out var offset)) {
                        PolarAlignment.Offset = offset;
                    }
                    //SearchRadius
                    if (TryGetValue<double>(message.Content, nameof(PolarAlignment.SearchRadius), out var searchRadius)) {
                        PolarAlignment.SearchRadius = searchRadius;
                    }

                    Interlocked.Exchange(ref brokerStartKickedAt, Stopwatch.GetTimestamp());
                    _ = ExecuteCommand.ExecuteAsync(null);
                    }
                  }
                  if (refused) {
                      await RefuseStart();
                  }
                } catch (Exception ex) {
                    Logger.Error(ex);
                }
            } else if (message.Topic == StopAlignmentTopic) {
                try {
                    // Meridian: KeepTrackingOff = true (emergency stop, Advanced API 2.2.15.5003+) leaves tracking off
                    var keepTrackingOff = TryGetValue<bool?>(message.Content, "KeepTrackingOff", out var keepOff) && keepOff == true;
                    Logger.Info($"Received message to stop polar alignment{(keepTrackingOff ? " (KeepTrackingOff)" : string.Empty)}");
                    if (keepTrackingOff) {
                        // Process-wide: also reaches a TPPA instruction running in a NINA sequence, and a run that is
                        // starting or still ending; set whether or not this panel runs one.
                        Instructions.PolarAlignment.RequestEmergencyTrackingOff();
                    }
                    Interlocked.Exchange(ref lastStopStamp, Stopwatch.GetTimestamp());
                    executeCTS?.Cancel();
                } catch {}
            }
        }

        /// <summary>
        /// Meridian: a start while the previous run has not fully returned is refused. The text goes to the log, a
        /// notification and the progress topic, which the Advanced API relays to its TPPA socket as a Status.
        /// </summary>
        private async Task RefuseStart() {
            bool ending;
            try {
                ending = executeCTS?.IsCancellationRequested ?? false;
            } catch (Exception) {
                ending = false;
            }
            var text = ending
                ? "TPPA start refused: previous run still ending"
                : "TPPA start refused: a run is already in progress";
            Logger.Warning($"{text} (Meridian patch)");
            Notification.ShowWarning(text);
            try {
                await messageBroker.Publish(new Instructions.PolarAlignmentProgressMessage(Guid.NewGuid(), new ApplicationStatus { Source = "TPPA", Status = text }));
            } catch (Exception ex) {
                Logger.Error(ex);
            }
        }

        private static bool TryGetValue<T>(object obj, string name, out T value) {
            value = default!;
            if (obj == null || string.IsNullOrEmpty(name))
                return false;

            Type type = obj.GetType();

            // Check for public property
            PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (property != null && property.CanRead) {
                object propValue = property.GetValue(obj);
                if (propValue is T typedValue) {
                    value = typedValue;
                    return true;
                }
                return false;
            }

            // Check for public field
            FieldInfo field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
            if (field != null) {
                object fieldValue = field.GetValue(obj);
                if (fieldValue is T typedValue) {
                    value = typedValue;
                    return true;
                }
                return false;
            }

            return false;
        }
    }
}