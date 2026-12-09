// <copyright>
// Copyright by the Spark Development Network
//
// Licensed under the Rock Community License (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
// http://www.rockrms.com/license
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.
// </copyright>
//
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Linq;
using System.Net.Mail;

using Rock.Attribute;
using Rock.Data;
using Rock.Model;
using Rock.Security;
using Rock.Web.Cache;
using Apollos.OneSignal.RestAPIv3.Client.Resources;
using Apollos.OneSignal.RestAPIv3.Client.Resources.Notifications;
using Apollos.OneSignal.RestAPIv3.Client.Serializers;
using Newtonsoft.Json.Linq;
using RestSharp;

namespace Rock.Communication.Transport
{
    /// <summary>
    /// Communication transport for sending push notifications using OneSignal
    /// </summary>
    [Description( "Sends a communication through OneSignal API" )]
    [Export( typeof( TransportComponent ) )]
    [ExportMetadata( "ComponentName", "OneSignal" )]
    [TextField( "AppId", "The App Id for your OneSignal account", true, "", "", 1 )]
    [EncryptedTextField( "RestAPIKey", "The Rest API key for your OneSignal account", true, "", "", 2, isPassword: true )]
    class OneSignal : TransportComponent
    {
        /// <summary>
        /// Gets the OneSignal REST API key. Keys saved before this setting was
        /// encrypted are still stored as plain text and cannot be decrypted, so
        /// those are returned as-is until an admin saves the setting again.
        /// </summary>
        private string GetRestApiKey()
        {
            string storedValue = GetAttributeValue( "RestAPIKey" );
            return Encryption.DecryptString( storedValue ) ?? storedValue;
        }

        private const string OneSignalApiUrl = "https://onesignal.com/api/v1";

        /// <summary>
        /// Sends a notification through OneSignal and checks that it went out.
        /// The client library's create call doesn't report failed sends, so the
        /// request is made here and the response read directly.
        /// </summary>
        /// <param name="options">The notification to send.</param>
        /// <param name="notificationId">The OneSignal notification id, when one was created.</param>
        /// <returns>Null when OneSignal sent the notification, otherwise a short reason it didn't.</returns>
        private string CreateNotification( NotificationCreateOptions options, out string notificationId )
        {
            notificationId = null;

            var request = new RestRequest( "notifications", Method.POST );
            request.AddHeader( "Authorization", string.Format( "Basic {0}", GetRestApiKey() ) );
            request.RequestFormat = DataFormat.Json;
            request.JsonSerializer = new NewtonsoftJsonSerializer();
            request.AddBody( options );

            IRestResponse response = new RestClient( OneSignalApiUrl ).Execute( request );

            if ( response.ResponseStatus != ResponseStatus.Completed )
            {
                if ( response.ErrorException != null )
                {
                    ExceptionLogService.LogException( new Exception( "Could not reach OneSignal.", response.ErrorException ), null );
                }

                return "Could not reach OneSignal";
            }

            int statusCode = ( int ) response.StatusCode;
            if ( statusCode < 200 || statusCode > 299 )
            {
                return string.Format( "OneSignal rejected the request (HTTP {0})", statusCode );
            }

            JObject result;
            try
            {
                result = JObject.Parse( response.Content ?? string.Empty );
            }
            catch ( Newtonsoft.Json.JsonReaderException )
            {
                return "OneSignal returned an unreadable response";
            }

            // OneSignal answers 200 with an empty id, and lists the reasons in
            // "errors", when none of the targeted devices could be sent to (for
            // example, when every id is invalid or unsubscribed).
            string id = result.Value<string>( "id" );
            int? recipients = result.Value<int?>( "recipients" );
            if ( string.IsNullOrWhiteSpace( id ) || recipients == 0 )
            {
                return "OneSignal did not send the notification to any device";
            }

            notificationId = id;
            return null;
        }

        private const string NoDevicesStatusNote = "No active personal devices with notifications enabled";

        /// <summary>
        /// Gets the OneSignal subscription ids of a person's devices in Rock,
        /// across all of the person's aliases. Only active devices with
        /// notifications turned on are returned.
        /// </summary>
        private static List<string> GetPersonDeviceIds( RockContext rockContext, int personId )
        {
            var personAliasIds = new PersonAliasService( rockContext ).Queryable()
                .Where( a => a.PersonId == personId )
                .Select( a => a.Id );

            var deviceIds = new PersonalDeviceService( rockContext ).Queryable()
                .Where( d =>
                    d.PersonAliasId.HasValue &&
                    personAliasIds.Contains( d.PersonAliasId.Value ) &&
                    d.IsActive &&
                    d.NotificationsEnabled &&
                    d.DeviceRegistrationId != null &&
                    d.DeviceRegistrationId != "" )
                .Select( d => d.DeviceRegistrationId )
                .ToList();

            return ToSubscriptionIds( deviceIds );
        }

        /// <summary>
        /// Keeps only the given device ids that belong to an active device in
        /// Rock with notifications turned on.
        /// </summary>
        private static List<string> GetRegisteredDeviceIds( RockContext rockContext, List<string> deviceIds )
        {
            var requestedIds = ToSubscriptionIds( deviceIds );
            if ( !requestedIds.Any() )
            {
                return requestedIds;
            }

            var registeredIds = new PersonalDeviceService( rockContext ).Queryable()
                .Where( d =>
                    requestedIds.Contains( d.DeviceRegistrationId ) &&
                    d.IsActive &&
                    d.NotificationsEnabled )
                .Select( d => d.DeviceRegistrationId )
                .ToList();

            return ToSubscriptionIds( registeredIds );
        }

        /// <summary>
        /// Gets the OneSignal subscription ids to send a RockMessage recipient's
        /// push to. A recipient with a person gets that person's devices, limited
        /// to the devices the caller picked when it named any. A recipient with
        /// no person gets only the devices it named that Rock has on record.
        /// </summary>
        private static List<string> GetRecipientDeviceIds( RockContext rockContext, RockMessageRecipient recipient )
        {
            var requestedIds = ( recipient.To ?? string.Empty )
                .Split( new[] { ',' }, StringSplitOptions.RemoveEmptyEntries )
                .ToList();

            if ( !recipient.PersonId.HasValue )
            {
                return GetRegisteredDeviceIds( rockContext, requestedIds );
            }

            var personDeviceIds = GetPersonDeviceIds( rockContext, recipient.PersonId.Value );

            // Only push recipients carry device ids in To; other recipient types
            // hold an email address or similar there.
            var selectedIds = recipient is RockPushMessageRecipient ? ToSubscriptionIds( requestedIds ) : new List<string>();
            if ( !selectedIds.Any() )
            {
                return personDeviceIds;
            }

            return personDeviceIds
                .Where( id => selectedIds.Contains( id, StringComparer.OrdinalIgnoreCase ) )
                .ToList();
        }

        /// <summary>
        /// Trims and de-duplicates device ids, dropping any that are not a
        /// OneSignal subscription id (a UUID). Rock can also hold device tokens
        /// from other push providers, which OneSignal would reject.
        /// </summary>
        private static List<string> ToSubscriptionIds( IEnumerable<string> deviceIds )
        {
            return deviceIds
                .Where( id => !string.IsNullOrWhiteSpace( id ) )
                .Select( id => id.Trim() )
                .Where( id => IsSubscriptionId( id ) )
                .Distinct( StringComparer.OrdinalIgnoreCase )
                .ToList();
        }

        private static bool IsSubscriptionId( string deviceId )
        {
            Guid parsed;
            return Guid.TryParse( deviceId, out parsed );
        }

        private static string NoDevicesMessage( RockMessageRecipient recipient )
        {
            var who = recipient.PersonId.HasValue
                ? string.Format( "person {0}", recipient.PersonId.Value )
                : "an anonymous recipient";

            return string.Format( "{0} for {1}.", NoDevicesStatusNote, who );
        }

        /// <summary>
        /// Sends the specified rock message.
        /// </summary>
        /// <param name="rockMessage">The rock message.</param>
        /// <param name="mediumEntityTypeId">The medium entity type identifier.</param>
        /// <param name="mediumAttributes">The medium attributes.</param>
        /// <param name="errorMessages">The error messages.</param>
        /// <returns></returns>
        public override bool Send( RockMessage rockMessage, int mediumEntityTypeId, Dictionary<string, string> mediumAttributes, out List<string> errorMessages )
        {
            errorMessages = new List<string>();

            var pushMessage = rockMessage as RockPushMessage;
            if ( pushMessage != null )
            {
                // Common Merge Field
                var mergeFields = Lava.LavaHelper.GetCommonMergeFields( null, rockMessage.CurrentPerson );
                foreach ( var mergeField in rockMessage.AdditionalMergeFields )
                {
                    mergeFields.AddOrReplace( mergeField.Key, mergeField.Value );
                }

                var recipients = rockMessage.GetRecipients();

                using ( var rockContext = new RockContext() )
                {
                    if ( pushMessage.SendSeperatelyToEachRecipient )
                    {
                        foreach ( var recipient in recipients )
                        {
                            try
                            {
                                var deviceIds = GetRecipientDeviceIds( rockContext, recipient );
                                if ( !deviceIds.Any() )
                                {
                                    errorMessages.Add( NoDevicesMessage( recipient ) );
                                    continue;
                                }

                                foreach ( var mergeField in mergeFields )
                                {
                                    recipient.MergeFields.AddOrIgnore( mergeField.Key, mergeField.Value );
                                }

                                PushMessage( deviceIds, pushMessage, recipient.MergeFields );
                            }
                            catch ( Exception ex )
                            {
                                errorMessages.Add( ex.Message );
                                ExceptionLogService.LogException( ex, null );
                            }
                        }
                    }
                    else
                    {
                        try
                        {
                            var deviceIds = new List<string>();
                            foreach ( var recipient in recipients )
                            {
                                var recipientDeviceIds = GetRecipientDeviceIds( rockContext, recipient );
                                if ( recipientDeviceIds.Any() )
                                {
                                    deviceIds.AddRange( recipientDeviceIds );
                                }
                                else
                                {
                                    errorMessages.Add( NoDevicesMessage( recipient ) );
                                }
                            }

                            deviceIds = deviceIds.Distinct( StringComparer.OrdinalIgnoreCase ).ToList();
                            if ( deviceIds.Any() )
                            {
                                PushMessage( deviceIds, pushMessage, mergeFields );
                            }
                        }
                        catch ( Exception ex )
                        {
                            errorMessages.Add( ex.Message );
                            ExceptionLogService.LogException( ex, null );
                        }
                    }
                }
            }

            return !errorMessages.Any();

        }

        /// <summary>
        /// Sends the specified communication from the Communication Wizard in Rock.
        /// </summary>
        /// <param name="communication">The communication.</param>
        /// <param name="mediumEntityTypeId">The medium entity type identifier.</param>
        /// <param name="mediumAttributes">The medium attributes.</param>
        /// <exception cref="System.NotImplementedException"></exception>
        public override void Send( Model.Communication communication, int mediumEntityTypeId, Dictionary<string, string> mediumAttributes )
        {
            using ( var communicationRockContext = new RockContext() )
            {
                // Requery the Communication
                communication = new CommunicationService( communicationRockContext )
                    .Queryable( "CreatedByPersonAlias.Person" )
                    .FirstOrDefault( c => c.Id == communication.Id );

                bool hasPendingRecipients;
                if ( communication != null &&
                    communication.Status == Model.CommunicationStatus.Approved &&
                    ( !communication.FutureSendDateTime.HasValue || communication.FutureSendDateTime.Value.CompareTo( RockDateTime.Now ) <= 0 ) )
                {
                    var qryRecipients = new CommunicationRecipientService( communicationRockContext ).Queryable();
                    hasPendingRecipients = qryRecipients
                        .Where( r =>
                            r.CommunicationId == communication.Id &&
                            r.Status == Model.CommunicationRecipientStatus.Pending &&
                            r.MediumEntityTypeId.HasValue &&
                            r.MediumEntityTypeId.Value == mediumEntityTypeId )
                        .Any();
                }
                else
                {
                    hasPendingRecipients = false;
                }

                if ( hasPendingRecipients )
                {
                    var currentPerson = communication.CreatedByPersonAlias?.Person;
                    var globalAttributes = GlobalAttributesCache.Get();
                    string publicAppRoot = globalAttributes.GetValue( "PublicApplicationRoot" ).EnsureTrailingForwardslash();
                    var mergeFields = Lava.LavaHelper.GetCommonMergeFields( null, currentPerson );

                    var personEntityTypeId = EntityTypeCache.Get( "Rock.Model.Person" ).Id;
                    var communicationEntityTypeId = EntityTypeCache.Get( "Rock.Model.Communication" ).Id;
                    var communicationCategoryId = CategoryCache.Get( Rock.SystemGuid.Category.HISTORY_PERSON_COMMUNICATIONS.AsGuid(), communicationRockContext ).Id;

                    bool recipientFound = true;
                    while ( recipientFound )
                    {
                        // make a new rockContext per recipient
                        var recipientRockContext = new RockContext();
                        var recipient = Model.Communication.GetNextPending( communication.Id, mediumEntityTypeId, recipientRockContext );
                        if (recipient != null)
                        {
                            if (ValidRecipient(recipient, communication.IsBulkCommunication))
                            {
                                var personId = recipient.PersonAlias?.PersonId;
                                var deviceIds = personId.HasValue
                                    ? GetPersonDeviceIds( recipientRockContext, personId.Value )
                                    : new List<string>();

                                if ( !deviceIds.Any() )
                                {
                                    recipient.Status = CommunicationRecipientStatus.Failed;
                                    recipient.StatusNote = NoDevicesStatusNote;
                                }
                                else
                                {
                                    try
                                    {
                                        var mergeObjects = recipient.CommunicationMergeValues(mergeFields);
                                        var message = ResolveText(communication.PushMessage, currentPerson, communication.EnabledLavaCommands, mergeObjects, publicAppRoot);
                                        var title = ResolveText(communication.PushTitle, currentPerson, communication.EnabledLavaCommands, mergeObjects, publicAppRoot);
                                        var sound = ResolveText( communication.PushSound, currentPerson, communication.EnabledLavaCommands, mergeObjects, publicAppRoot );
                                        var data = ResolveText(communication.PushData, currentPerson, communication.EnabledLavaCommands, mergeFields, publicAppRoot);
                                        var jsonData = Newtonsoft.Json.JsonConvert.DeserializeObject<PushData>(data);
                                        var url = jsonData.Url;
                                        string appId = GetAttributeValue("AppId");

                                        var options = new NotificationCreateOptions
                                        {
                                            AppId = new Guid(appId),
                                            IncludePlayerIds = deviceIds
                                        };

                                        options.Headings.Add(LanguageCodes.English, title);
                                        options.Contents.Add(LanguageCodes.English, message);
                                        options.Url = url;

                                        string notificationId;
                                        string sendError = CreateNotification( options, out notificationId );

                                        recipient.TransportEntityTypeName = this.GetType().FullName;

                                        if ( sendError != null )
                                        {
                                            recipient.Status = CommunicationRecipientStatus.Failed;
                                            recipient.StatusNote = sendError;
                                        }
                                        else
                                        {
                                            recipient.Status = CommunicationRecipientStatus.Delivered;
                                            recipient.SendDateTime = RockDateTime.Now;
                                            recipient.UniqueMessageId = notificationId;

                                            try
                                            {
                                                var historyService = new HistoryService(recipientRockContext);
                                                historyService.Add(new History
                                                {
                                                    CreatedByPersonAliasId = communication.SenderPersonAliasId,
                                                    EntityTypeId = personEntityTypeId,
                                                    CategoryId = communicationCategoryId,
                                                    EntityId = recipient.PersonAlias.PersonId,
                                                    Verb = History.HistoryVerb.Sent.ConvertToString().ToUpper(),
                                                    ChangeType = History.HistoryChangeType.Record.ToString(),
                                                    ValueName = "Push Notification",
                                                    Caption = message.Truncate(200),
                                                    RelatedEntityTypeId = communicationEntityTypeId,
                                                    RelatedEntityId = communication.Id
                                                });
                                            }
                                            catch (Exception ex)
                                            {
                                                ExceptionLogService.LogException(ex, null);
                                            }
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        recipient.Status = CommunicationRecipientStatus.Failed;
                                        recipient.StatusNote = "OneSignal Exception: " + ex.Message;
                                        ExceptionLogService.LogException(ex, null);
                                    }
                                }
                            }

                            recipientRockContext.SaveChanges();
                        }
                        else
                        {
                            recipientFound = false;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Pushes the message.
        /// </summary>
        /// <param name="sender">The sender.</param>
        /// <param name="to">The OneSignal subscription ids of the devices to send to.</param>
        /// <param name="emailMessage">The email message.</param>
        /// <param name="mergeFields">The merge fields.</param>
        /// <exception cref="Exception">OneSignal did not send the notification.</exception>
        //private void PushMessage( Sender sender, List<string> to, RockPushMessage pushMessage, Dictionary<string, object> mergeFields )
        private void PushMessage( List<string> to, RockPushMessage pushMessage, Dictionary<string, object> mergeFields )
        {
            string title = ResolveText( pushMessage.Title, pushMessage.CurrentPerson, pushMessage.EnabledLavaCommands, mergeFields, pushMessage.AppRoot, pushMessage.ThemeRoot );
            string sound = ResolveText( pushMessage.Sound, pushMessage.CurrentPerson, pushMessage.EnabledLavaCommands, mergeFields, pushMessage.AppRoot, pushMessage.ThemeRoot );
            string message = ResolveText( pushMessage.Message, pushMessage.CurrentPerson, pushMessage.EnabledLavaCommands, mergeFields, pushMessage.AppRoot, pushMessage.ThemeRoot );
            string url = ResolveText(pushMessage.Data.Url, pushMessage.CurrentPerson, pushMessage.EnabledLavaCommands, mergeFields, pushMessage.AppRoot, pushMessage.ThemeRoot);
            string appId = GetAttributeValue( "AppId" );

            var options = new NotificationCreateOptions
            {
                AppId = new Guid( appId ),
                IncludePlayerIds = to
            };

            options.Headings.Add(LanguageCodes.English, title );
            options.Contents.Add(LanguageCodes.English, message );
            options.Url = url;

            string notificationId;
            string sendError = CreateNotification( options, out notificationId );
            if ( sendError != null )
            {
                throw new Exception( sendError );
            }

        }
    }
}
