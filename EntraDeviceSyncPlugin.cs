using Disco.Models.Repository;
using Disco.Services;
using Disco.Services.Authorization;
using Disco.Services.Plugins;
using Disco.Services.Plugins.Features.UIExtension;
using Disco.Services.Tasks;
using Disco.Services.Users;
using Disco.Data.Repository;
using Disco.Models.UI.Device;
using Disco.Models.UI.Job;
using Quartz;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Helpers;
using System.Web.Mvc;
using System.Web.Script.Serialization;

namespace SHSC.DiscoEntraDeviceSync
{
    [Plugin(Id = "SHSC.EntraDeviceSync", Name = "Entra Device Sync", Author = "St Helena Secondary College", Url = "https://github.com/SHSC-JMS/DiscoEntraDeviceSync", HostVersionMin = "2.6.26060.0000", HostVersionMax = "2.6.26060.9999")]
    public sealed class EntraDeviceSyncPlugin : Plugin
    {
        public override void Install(DiscoDataContext database, ScheduledTaskStatus status)
        {
            // A fresh installation must never begin modifying production data before
            // an administrator has reviewed a logged test run.
            EntraSettings.SetDryRun(database, true);
            database.SaveChanges();
        }
        public override void AfterUpdate(DiscoDataContext database, PluginManifest previousManifest)
        {
            EntraSettings.SetDryRun(database, true);
            database.SaveChanges();
        }
    }

    [PluginFeature(Id = "SHSC.EntraDeviceSync.CertificateAlert", Name = "Entra Sync Certificate Expiry Alert")]
    public sealed class EntraCertificateExpiryAlert : UIExtensionFeature<JobIndexModel>
    {
        public override void Initialize(DiscoDataContext database) { Register(); }
        public override UIExtensionResult ExecuteAction(ControllerContext context, JobIndexModel model)
        {
            using (DiscoDataContext database = new DiscoDataContext())
            {
                EntraSettings settings = EntraSettings.Load(database);
                if (string.IsNullOrWhiteSpace(settings.CertificateThumbprint)) return Nothing();
                X509Certificate2 cert = EntraSyncWorker.FindCertificate(settings.CertificateThumbprint);
                if (cert == null) return Literal("<div class='error' style='margin:1em 0;padding:10px'>Entra Device Sync alert: the configured certificate cannot be found. <a href='/Config/Plugins/SHSC.EntraDeviceSync'>Review configuration</a>.</div>");
                int days = (int)Math.Ceiling((cert.NotAfter - DateTime.Now).TotalDays);
                if (days > 30) return Nothing();
                return Literal("<div class='error' style='margin:1em 0;padding:10px'>Entra Device Sync alert: the Entra certificate " + HttpUtility.HtmlEncode(cert.Thumbprint) + " expires " + HttpUtility.HtmlEncode(cert.NotAfter.ToString("d")) + " (" + days + " day(s)). <a href='/Config/Plugins/SHSC.EntraDeviceSync'>Review configuration</a>.</div>");
            }
        }
    }

    // Disco's built-in Details tab renders only its own hardware-detail keys.
    // This extension presents the values owned by this plug-in without changing
    // that built-in view or exposing these values as editable device fields.
    [PluginFeature(Id = "SHSC.EntraDeviceSync.DeviceTab", Name = "Entra Device Sync Device Tab")]
    public sealed class EntraDeviceSyncDeviceTab : UIExtensionFeature<DeviceShowModel>
    {
        private const string Scope = "SHSC.EntraDeviceSync";

        public override void Initialize(DiscoDataContext database) { Register(); }

        public override UIExtensionResult ExecuteAction(ControllerContext context, DeviceShowModel model)
        {
            if (model == null || model.Device == null || model.Device.DeviceDetails == null) return Nothing();

            Dictionary<string, string> values = new Dictionary<string, string> {
                { "Intune device ID", model.Device.DeviceDetails.GetDetail(Scope, "IntuneDeviceId") },
                { "Entra device ID", model.Device.DeviceDetails.GetDetail(Scope, "EntraDeviceId") },
                { "Intune device name", model.Device.DeviceDetails.GetDetail(Scope, "DeviceName") },
                { "Autopilot Group Tag", model.Device.DeviceDetails.GetDetail(Scope, "GroupTag") },
                { "OS version", model.Device.DeviceDetails.GetDetail(Scope, "OSVersion") },
                { "Manufacturer", model.Device.DeviceDetails.GetDetail(Scope, "Manufacturer") },
                { "Model", model.Device.DeviceDetails.GetDetail(Scope, "Model") },
                { "Last Intune Checkin", model.Device.DeviceDetails.GetDetail(Scope, "LastSyncDateTime") }
            };
            if (values.All(v => string.IsNullOrWhiteSpace(v.Value))) return Nothing();

            const string panelId = "DeviceDetailTab-SHSCEntraDeviceSync";
            StringBuilder html = new StringBuilder();
            html.Append("<div id='").Append(panelId).Append("' class='DevicePart' style='display:none'><div class='DeviceDetailTab-DetailsContainer'><h2>Entra Device Sync</h2><table><tbody>");
            foreach (KeyValuePair<string, string> value in values)
            {
                html.Append("<tr><th>").Append(HttpUtility.HtmlEncode(value.Key)).Append("</th><td>")
                    .Append(HttpUtility.HtmlEncode(string.IsNullOrWhiteSpace(value.Value) ? "Not recorded" : value.Value)).Append("</td></tr>");
            }
            html.Append("</tbody></table></div></div>");
            string panel = HttpUtility.JavaScriptStringEncode(html.ToString());
            string script = "$(function(){var $tabs=$('#DeviceDetailTabs');if(!$('#" + panelId + "').length){$tabs.append('" + panel + "');$('#DeviceDetailTabItems').append('<li><a href=#" + panelId + ">Entra Device Sync</a></li>');if($tabs.hasClass('ui-tabs')){$tabs.tabs('refresh');}else{$tabs.tabs();}}});";
            return ScriptInline(script);
        }
    }

    [PluginFeature(Id = "SHSC.EntraDeviceSync.BitLockerButton", Name = "Entra BitLocker Recovery Button")]
    public sealed class EntraBitLockerRecoveryButton : UIExtensionFeature<DeviceShowModel>
    {
        public override void Initialize(DiscoDataContext database) { Register(); }
        public override UIExtensionResult ExecuteAction(ControllerContext context, DeviceShowModel model)
        {
            int count;
            string value = model == null || model.Device == null || model.Device.DeviceDetails == null ? null : model.Device.DeviceDetails.GetDetail("SHSC.EntraDeviceSync", "BitLockerRecoveryKeyCount");
            if (!int.TryParse(value, out count) || count < 1) return Nothing();
            string url = new UrlHelper(context.RequestContext).RouteUrl("Plugin", new { PluginId = "SHSC.EntraDeviceSync", PluginAction = "BitLockerRecovery", serial = model.Device.SerialNumber });
            return ScriptInline("$(function(){var b=$('<a/>',{class:'button small',href:'#',text:'Entra BitLocker Recovery'});b.on('click',function(e){e.preventDefault();$.get('" + HttpUtility.JavaScriptStringEncode(url) + "',function(h){$('<div/>',{html:h,title:'Entra BitLocker Recovery'}).dialog({modal:true,width:980,height:420,close:function(){$(this).remove();}});});});$('#Device_Show_Device_Actions').append(b);});");
        }
    }

    [PluginFeature(Id = "SHSC.EntraDeviceSync.LapsButton", Name = "Entra LAPS Password Button")]
    public sealed class EntraLapsPasswordButton : UIExtensionFeature<DeviceShowModel>
    {
        public override void Initialize(DiscoDataContext database) { Register(); }
        public override UIExtensionResult ExecuteAction(ControllerContext context, DeviceShowModel model)
        {
            if (model == null || model.Device == null || model.Device.DeviceDetails == null || string.IsNullOrWhiteSpace(model.Device.DeviceDetails.GetDetail("SHSC.EntraDeviceSync", "EntraDeviceId"))) return Nothing();
            string serial = model.Device.SerialNumber;
            string url = new UrlHelper(context.RequestContext).RouteUrl("Plugin", new { PluginId = "SHSC.EntraDeviceSync", PluginAction = "EntraLaps", serial = serial });
            return ScriptInline("$(function(){var b=$('<a/>',{class:'button small',href:'#',text:'Entra LAPS Password'});b.on('click',function(e){e.preventDefault();$.get('" + HttpUtility.JavaScriptStringEncode(url) + "',function(h){$('<div/>',{html:h,title:'LOCAL ADMINISTRATION PASSWORD FOR: " + HttpUtility.JavaScriptStringEncode(serial) + "'}).dialog({modal:true,width:620,height:310,close:function(){$(this).remove();}});});});$('#Device_Show_Device_Actions').append(b);});");
        }
    }

    [PluginFeature(Id = "SHSC.EntraDeviceSync.AdminLoginButton", Name = "Entra administrator login button")]
    public sealed class EntraAdminLoginButton : UIExtensionFeature<DeviceShowModel>
    {
        public override void Initialize(DiscoDataContext database) { Register(); }
        public override UIExtensionResult ExecuteAction(ControllerContext context, DeviceShowModel model)
        {
            if (model == null || model.Device == null || model.Device.DeviceDetails == null) return Nothing();
            EntraSettings settings;
            using (DiscoDataContext database = new DiscoDataContext()) settings = EntraSettings.Load(database);
            if (string.IsNullOrWhiteSpace(settings.EntraAdminAccountName) || string.IsNullOrWhiteSpace(settings.DeviceCertificateRootThumbprint) || string.IsNullOrWhiteSpace(model.Device.DeviceDetails.GetDetail("SHSC.EntraDeviceSync", "EntraDeviceId"))) return Nothing();
            string url = new UrlHelper(context.RequestContext).RouteUrl("Plugin", new { PluginId = "SHSC.EntraDeviceSync", PluginAction = "EntraAdminLogin", serial = model.Device.SerialNumber });
            return ScriptInline("$(function(){var b=$('<a/>',{class:'button small',href:'#',text:'Entra Admin Login'});b.on('click',function(e){e.preventDefault();$.get('" + HttpUtility.JavaScriptStringEncode(url) + "',function(h){$('<div/>',{html:h,title:'ENTRA ADMIN LOGIN: " + HttpUtility.JavaScriptStringEncode(model.Device.SerialNumber) + "'}).dialog({modal:true,width:520,close:function(){$(this).remove();}});});});$('#Device_Show_Device_Actions').append(b);});");
        }
    }

    public sealed class EntraDeviceSyncConfiguration : PluginConfigurationHandler
    {
        public override PluginConfigurationHandlerGetResponse Get(Disco.Data.Repository.DiscoDataContext database, Controller controller)
        {
            return Response<ConfigurationPage>(new ConfigurationPageModel { Settings = EntraSettings.Load(database), Profiles = database.DeviceProfiles.OrderBy(p => p.Name).ToList() });
        }

        public override bool Post(Disco.Data.Repository.DiscoDataContext database, FormCollection form, Controller controller)
        {
            int profileId = 0;
            string profileValue = form["DeviceProfileId"] ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(profileValue) && (!int.TryParse(profileValue, out profileId) || database.DeviceProfiles.Find(profileId) == null))
            {
                controller.ModelState.AddModelError("DeviceProfileId", "Choose a valid fallback profile, or leave it blank.");
                return false;
            }
            EntraSettings settings = new EntraSettings {
                TenantId = (form["TenantId"] ?? string.Empty).Trim(), ClientId = (form["ClientId"] ?? string.Empty).Trim(), ServerUrl = EntraSettings.NormalizeServerUrl(form["ServerUrl"]),
                CertificateThumbprint = NormalizeThumbprint(form["CertificateThumbprint"]), DeviceProfileId = profileId, GroupTagMappings = form["GroupTagMappings"] ?? string.Empty,
                DailySyncTimes = form["DailySyncTimes"] ?? string.Empty, EveryHours = form["EveryHours"] ?? string.Empty, AuditUserId = (form["AuditUserId"] ?? string.Empty).Trim(), AddDeviceComments = string.Equals(form["AddDeviceComments"], "true", StringComparison.OrdinalIgnoreCase), VerboseLogging = string.Equals(form["VerboseLogging"], "true", StringComparison.OrdinalIgnoreCase), DryRun = string.Equals(form["DryRun"], "true", StringComparison.OrdinalIgnoreCase), OverwriteExistingDeviceAssignment = string.Equals(form["OverwriteExistingDeviceAssignment"], "true", StringComparison.OrdinalIgnoreCase),
                DeviceCertificateRootThumbprint = NormalizeThumbprint(form["DeviceCertificateRootThumbprint"]), DeviceCertificateCommonNameSuffix = (form["DeviceCertificateCommonNameSuffix"] ?? string.Empty).Trim(), DeviceCertificateTemplateName = (form["DeviceCertificateTemplateName"] ?? string.Empty).Trim(), EntraAdminAccountName = (form["EntraAdminAccountName"] ?? string.Empty).Trim(),
                PrimaryUserProfileIds = string.Join(",", (form.GetValues("PrimaryUserProfileIds") ?? new string[0]).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()))
            };
            Guid value;
            if (!Guid.TryParse(settings.TenantId, out value)) { controller.ModelState.AddModelError("TenantId", "Enter the Tenant ID emitted by the setup script."); return false; }
            if (!Guid.TryParse(settings.ClientId, out value)) { controller.ModelState.AddModelError("ClientId", "Enter the Client ID emitted by the setup script."); return false; }
            if (!settings.HasValidServerUrl) { controller.ModelState.AddModelError("ServerUrl", "Replace YourDiscoServer.domain.com with the HTTPS URL used to access this Disco server."); return false; }
            if (settings.CertificateThumbprint.Length != 40) { controller.ModelState.AddModelError("CertificateThumbprint", "Enter the SHA-1 certificate thumbprint emitted by the setup script."); return false; }
            if (!string.IsNullOrWhiteSpace(settings.DeviceCertificateRootThumbprint) && settings.DeviceCertificateRootThumbprint.Length != 40) { controller.ModelState.AddModelError("DeviceCertificateRootThumbprint", "Enter the SHA-1 thumbprint of the trusted device-certificate root CA."); return false; }
            try { settings.ParseMappings(); }
            catch (ArgumentException ex) { controller.ModelState.AddModelError("GroupTagMappings", ex.Message); return false; }
            if (settings.DeviceProfileId == 0 && settings.ParseMappings().Count == 0) { controller.ModelState.AddModelError("GroupTagMappings", "Configure at least one Group Tag mapping or a fallback profile."); return false; }
            try
            {
                foreach (int selectedProfileId in settings.ParsePrimaryUserProfileIds())
                    if (database.DeviceProfiles.Find(selectedProfileId) == null) throw new ArgumentException("Choose only device profiles listed below for primary-user matching.");
            }
            catch (ArgumentException ex) { controller.ModelState.AddModelError("PrimaryUserProfileIds", ex.Message); return false; }
            try { settings.ParseDailyTimes(); }
            catch (ArgumentException ex) { controller.ModelState.AddModelError("DailySyncTimes", ex.Message); return false; }
            int hours; if (!string.IsNullOrWhiteSpace(settings.EveryHours) && (!int.TryParse(settings.EveryHours, out hours) || hours < 1 || hours > 168)) { controller.ModelState.AddModelError("EveryHours", "Every X hours must be blank or a whole number from 1 to 168."); return false; }
            if (settings.AddDeviceComments && string.IsNullOrWhiteSpace(settings.AuditUserId)) { controller.ModelState.AddModelError("AuditUserId", "Enter the Disco user ID used for automated comments."); return false; }
            settings.Save(database);
            return true;
        }

        internal static string NormalizeThumbprint(string value) { return new string((value ?? string.Empty).Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant(); }
    }

    public sealed class ConfigurationPage : WebViewPage
    {
        public override void Execute()
        {
            ConfigurationPageModel m = ViewData.Model as ConfigurationPageModel;
            if (m == null) return;
            WriteLiteral("<style>.entra-config{max-width:980px}.entra-config .entra-section{background:#fff;border:1px solid #d6dce3;border-left:4px solid #2879b9;border-radius:3px;padding:18px 22px;margin:18px 0;box-shadow:0 1px 2px rgba(0,0,0,.04)}.entra-config h2{margin:0 0 7px;color:#1f4f75}.entra-config h3{margin:16px 0 6px;color:#345}.entra-config .hint{color:#596775;margin:4px 0 13px}.entra-config select[multiple]{min-width:360px;padding:5px}.entra-config table{margin-top:12px;width:100%;border-collapse:collapse}.entra-config th,.entra-config td{padding:7px;border-bottom:1px solid #e3e8ed;text-align:left}.entra-config th{background:#f3f7fa}</style><div class='entra-config'><div class='entra-section'><h2>Microsoft Entra / Intune connection</h2><p class='hint'>Use the setup link on the plug-in page to create the application registration. Run the downloaded script as an administrator on this Disco web server.</p>");
            TextBox("ServerUrl", "Disco server URL", m.Settings.ServerUrl);
            WriteLiteral("<p class='field-validation-valid'>The HTTPS address users use to access this Disco server, for example https://devices.example.edu.au. It is used for plug-in links; it is not sent to Microsoft Graph.</p>");
            TextBox("TenantId", "Tenant ID", m.Settings.TenantId);
            TextBox("ClientId", "Application (client) ID", m.Settings.ClientId);
            TextBox("CertificateThumbprint", "Certificate thumbprint", m.Settings.CertificateThumbprint);
            WriteLiteral("</div><div class='entra-section'><h2>Entra administrator login companion</h2><p class='hint'>The Intune-deployed client proves its device identity with a Cloudpath-issued machine certificate. Configure the issuer policy before enabling client transactions.</p>");
            TextBox("DeviceCertificateRootThumbprint", "Trusted device certificate root thumbprint", m.Settings.DeviceCertificateRootThumbprint);
            TextBox("DeviceCertificateCommonNameSuffix", "Device certificate common-name suffix", m.Settings.DeviceCertificateCommonNameSuffix);
            TextBox("DeviceCertificateTemplateName", "Device certificate template name", m.Settings.DeviceCertificateTemplateName);
            TextBox("EntraAdminAccountName", "Local Entra LAPS account name", m.Settings.EntraAdminAccountName);
            WriteLiteral("</div><div class='entra-section'><h2>Sync schedule and audit</h2>");
            TextBox("DailySyncTimes", "Daily sync times", m.Settings.DailySyncTimes);
            WriteLiteral("<p class='field-validation-valid'>Optional. Comma-separated local server times in 24-hour HH:mm format, for example 06:30,12:00,18:30.</p>");
            TextBox("EveryHours", "Also sync every X hours", m.Settings.EveryHours);
            WriteLiteral("<p class='field-validation-valid'>Optional. Leave blank to disable interval synchronisation. Scheduled checks run every minute.</p>");
            TextBox("AuditUserId", "Automated comment author", m.Settings.AuditUserId);
            WriteLiteral("<div class='editor-label'>Device comments</div><div class='editor-field'><label><input type='checkbox' name='AddDeviceComments' value='true'"); if (m.Settings.AddDeviceComments) WriteLiteral(" checked='checked'"); WriteLiteral("> Add a device comment when the plug-in makes a material change</label></div>");
            WriteLiteral("<div class='editor-label'>Diagnostics</div><div class='editor-field'><label><input type='checkbox' name='VerboseLogging' value='true'"); if (m.Settings.VerboseLogging) WriteLiteral(" checked='checked'"); WriteLiteral("> Write verbose per-device diagnostic details to the Disco plug-in log</label></div>");
            WriteLiteral("</div><div class='entra-section'><h2>Device profiles</h2><p class='hint'>Profiles determine which Intune devices are created or updated by the device sync.</p><div class='editor-label'><label for='GroupTagMappings'>Autopilot Group Tag mappings</label></div><div class='editor-field'><textarea id='GroupTagMappings' name='GroupTagMappings' rows='8' cols='64' placeholder='STUDENTS|3&#10;STAFF|4'>"); Write(HttpUtility.HtmlEncode(m.Settings.GroupTagMappings ?? string.Empty)); WriteLiteral("</textarea><p class='field-validation-valid'>One mapping per line: Group Tag | Disco profile ID.</p></div>");
            WriteLiteral("<div class='editor-label'><label for='DeviceProfileId'>Fallback profile</label></div><div class='editor-field'><select name='DeviceProfileId' id='DeviceProfileId'><option value=''>No fallback - skip unmapped tags</option>");
            foreach (DeviceProfile p in m.Profiles) { WriteLiteral("<option value='"); Write(p.Id); WriteLiteral("'"); if (p.Id == m.Settings.DeviceProfileId) WriteLiteral(" selected='selected'"); WriteLiteral(">"); Write(HttpUtility.HtmlEncode(p.ToString())); WriteLiteral("</option>"); }
            WriteLiteral("</select><p class='field-validation-valid'>Used only when a device has no Group Tag mapping.</p><h3>Assign devices to their Intune primary user</h3><p class='hint'>Only devices in the selected profiles are matched. The Intune primary-user UPN must match exactly one Disco user. Leave every profile unselected to disable this feature.</p><div class='editor-label'><label for='PrimaryUserProfileIds'>Profiles eligible for primary-user matching</label></div><div class='editor-field'><select name='PrimaryUserProfileIds' id='PrimaryUserProfileIds' multiple='multiple' size='6'>"); foreach (DeviceProfile p in m.Profiles) { WriteLiteral("<option value='"); Write(p.Id); WriteLiteral("'"); if (m.Settings.ParsePrimaryUserProfileIds().Contains(p.Id)) WriteLiteral(" selected='selected'"); WriteLiteral(">"); Write(HttpUtility.HtmlEncode(p.ToString())); WriteLiteral("</option>"); } WriteLiteral("</select></div><div class='editor-label'>Existing assignments</div><div class='editor-field'><label><input type='checkbox' name='OverwriteExistingDeviceAssignment' value='true'"); if (m.Settings.OverwriteExistingDeviceAssignment) WriteLiteral(" checked='checked'"); WriteLiteral("> Overwrite existing Device Assignment</label><p class='hint'>Off by default. When disabled, only unassigned devices are assigned to their Intune primary user.</p></div><table><thead><tr><th>Profile ID</th><th>Name</th><th>Short name</th></tr></thead><tbody>"); foreach (DeviceProfile p in m.Profiles) { WriteLiteral("<tr><td>"); Write(p.Id); WriteLiteral("</td><td>"); Write(HttpUtility.HtmlEncode(p.Name)); WriteLiteral("</td><td>"); Write(HttpUtility.HtmlEncode(p.ShortName)); WriteLiteral("</td></tr>"); } WriteLiteral("</tbody></table></div><div class='entra-section'><div class='editor-label'>Safety mode</div><div class='editor-field'><label><input type='checkbox' name='DryRun' value='true'"); if (m.Settings.DryRun) WriteLiteral(" checked='checked'"); WriteLiteral("> Don't commit changes - Log only</label><p class='hint'>A test run should be executed before enabling changes to ensure no unintended changes will be made.</p></div></div><p><a href='"); Write(HttpUtility.HtmlAttributeEncode(m.Settings.PluginPageUrl())); WriteLiteral("'>Open Entra Device Sync</a></p></div>");
        }
        private void TextBox(string name, string label, string value) { WriteLiteral("<div class='editor-label'><label for='"); Write(name); WriteLiteral("'>"); Write(HttpUtility.HtmlEncode(label)); WriteLiteral("</label></div><div class='editor-field'><input type='text' size='52' id='"); Write(name); WriteLiteral("' name='"); Write(name); WriteLiteral("' value='"); Write(HttpUtility.HtmlAttributeEncode(value ?? string.Empty)); WriteLiteral("'></div>"); }
    }
    public sealed class ConfigurationPageModel { public EntraSettings Settings { get; set; } public List<DeviceProfile> Profiles { get; set; } }

    public sealed class EntraSettings
    {
        private const string Scope = "Plugin:SHSC.EntraDeviceSync";
        public string TenantId { get; set; } public string ClientId { get; set; } public string CertificateThumbprint { get; set; } public string ServerUrl { get; set; } public int DeviceProfileId { get; set; } public string GroupTagMappings { get; set; } public string PrimaryUserProfileIds { get; set; } public string DailySyncTimes { get; set; } public string EveryHours { get; set; } public string AuditUserId { get; set; } public bool AddDeviceComments { get; set; } public bool VerboseLogging { get; set; } public bool DryRun { get; set; } public bool OverwriteExistingDeviceAssignment { get; set; }
        public string DeviceCertificateRootThumbprint { get; set; } public string DeviceCertificateCommonNameSuffix { get; set; } public string DeviceCertificateTemplateName { get; set; } public string EntraAdminAccountName { get; set; }
        public bool HasValidServerUrl { get { return !string.IsNullOrWhiteSpace(ServerUrl) && !string.Equals(ServerUrl, "YourDiscoServer.domain.com", StringComparison.OrdinalIgnoreCase); } }
        public bool IsConfigured { get { return !string.IsNullOrWhiteSpace(TenantId) && !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(CertificateThumbprint) && HasValidServerUrl && (DeviceProfileId > 0 || ParseMappings().Count > 0); } }
        public static EntraSettings Load(Disco.Data.Repository.DiscoDataContext db)
        {
            Dictionary<string, string> values = db.ConfigurationItems.Where(i => i.Scope == Scope).ToDictionary(i => i.Key, i => i.Value);
            int profileId; int.TryParse(Value(values, "DeviceProfileId"), out profileId);
            bool addComments; bool.TryParse(Value(values, "AddDeviceComments", "true"), out addComments); bool verbose; bool.TryParse(Value(values, "VerboseLogging", "false"), out verbose); bool dryRun; bool.TryParse(Value(values, "DryRun", "true"), out dryRun); bool overwriteExistingDeviceAssignment; bool.TryParse(Value(values, "OverwriteExistingDeviceAssignment", "false"), out overwriteExistingDeviceAssignment);
            return new EntraSettings { TenantId = Value(values, "TenantId"), ClientId = Value(values, "ClientId"), CertificateThumbprint = Value(values, "CertificateThumbprint"), ServerUrl = Value(values, "ServerUrl", "YourDiscoServer.domain.com"), DeviceProfileId = profileId, GroupTagMappings = Value(values, "GroupTagMappings"), PrimaryUserProfileIds = Value(values, "PrimaryUserProfileIds"), DailySyncTimes = Value(values, "DailySyncTimes"), EveryHours = Value(values, "EveryHours"), AuditUserId = Value(values, "AuditUserId", "SHSC\\DiscoSync"), AddDeviceComments = addComments, VerboseLogging = verbose, DryRun = dryRun, OverwriteExistingDeviceAssignment = overwriteExistingDeviceAssignment, DeviceCertificateRootThumbprint = Value(values, "DeviceCertificateRootThumbprint", "08A07EC358010846622856C411A72243ADC12B9E"), DeviceCertificateCommonNameSuffix = Value(values, "@devices.sthelena.vic.edu.au"), DeviceCertificateTemplateName = Value(values, "DeviceCertificateTemplateName", "username@devices.sthelena.vic.edu.au"), EntraAdminAccountName = Value(values, "EntraAdminAccountName") };
        }
        public void Save(Disco.Data.Repository.DiscoDataContext db) { Put(db, "TenantId", TenantId); Put(db, "ClientId", ClientId); Put(db, "CertificateThumbprint", CertificateThumbprint); Put(db, "ServerUrl", ServerUrl); Put(db, "DeviceProfileId", DeviceProfileId.ToString()); Put(db, "GroupTagMappings", GroupTagMappings); Put(db, "PrimaryUserProfileIds", PrimaryUserProfileIds); Put(db, "DailySyncTimes", DailySyncTimes); Put(db, "EveryHours", EveryHours); Put(db, "AuditUserId", AuditUserId); Put(db, "AddDeviceComments", AddDeviceComments.ToString()); Put(db, "VerboseLogging", VerboseLogging.ToString()); Put(db, "DryRun", DryRun.ToString()); Put(db, "OverwriteExistingDeviceAssignment", OverwriteExistingDeviceAssignment.ToString()); Put(db, "DeviceCertificateRootThumbprint", DeviceCertificateRootThumbprint); Put(db, "DeviceCertificateCommonNameSuffix", DeviceCertificateCommonNameSuffix); Put(db, "DeviceCertificateTemplateName", DeviceCertificateTemplateName); Put(db, "EntraAdminAccountName", EntraAdminAccountName); }
        public static void SetDryRun(Disco.Data.Repository.DiscoDataContext db, bool value) { Put(db, "DryRun", value.ToString()); }
        public string PluginPageUrl() { return (ServerUrl ?? string.Empty).TrimEnd('/') + "/Plugin/SHSC.EntraDeviceSync/Index"; }
        public static string NormalizeServerUrl(string value) { Uri uri; if (!Uri.TryCreate((value ?? string.Empty).Trim(), UriKind.Absolute, out uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) || !string.IsNullOrWhiteSpace(uri.Query) || !string.IsNullOrWhiteSpace(uri.Fragment)) return null; return uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/'); }
        public Dictionary<string, int> ParseMappings() { Dictionary<string, int> result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); foreach (string sourceLine in (GroupTagMappings ?? string.Empty).Replace("\r", string.Empty).Split('\n')) { string line = sourceLine.Trim(); if (line.Length == 0) continue; string[] pair = line.Split('|'); int id; if (pair.Length != 2 || string.IsNullOrWhiteSpace(pair[0]) || !int.TryParse(pair[1].Trim(), out id) || id <= 0) throw new ArgumentException("Each Group Tag mapping must be in the format Group Tag|Profile ID."); if (result.ContainsKey(pair[0].Trim())) throw new ArgumentException("Each Group Tag can appear only once."); result.Add(pair[0].Trim(), id); } return result; }
        public HashSet<int> ParsePrimaryUserProfileIds() { HashSet<int> result = new HashSet<int>(); foreach (string raw in (PrimaryUserProfileIds ?? string.Empty).Split(',')) { string value = raw.Trim(); if (value.Length == 0) continue; int id; if (!int.TryParse(value, out id) || id <= 0) throw new ArgumentException("Primary-user matching profiles must be valid profile IDs."); result.Add(id); } return result; }
        public List<TimeSpan> ParseDailyTimes() { List<TimeSpan> result = new List<TimeSpan>(); foreach (string value in (DailySyncTimes ?? string.Empty).Split(',')) { string time = value.Trim(); if (time.Length == 0) continue; TimeSpan parsed; if (!TimeSpan.TryParseExact(time, "hh\\:mm", null, out parsed)) throw new ArgumentException("Daily sync times must use 24-hour HH:mm format."); if (!result.Contains(parsed)) result.Add(parsed); } return result; }
        private static string Value(Dictionary<string, string> values, string key, string defaultValue = "") { return values.ContainsKey(key) ? values[key] : defaultValue; }
        private static void Put(Disco.Data.Repository.DiscoDataContext db, string key, string value) { ConfigurationItem item = db.ConfigurationItems.SingleOrDefault(i => i.Scope == Scope && i.Key == key); if (item == null) db.ConfigurationItems.Add(new ConfigurationItem { Scope = Scope, Key = key, Value = value ?? string.Empty }); else item.Value = value ?? string.Empty; }
    }

    // Disco discovers ScheduledTask subclasses when a plug-in is installed. The task
    // wakes each minute; the configuration determines whether that minute is due.
    public sealed class EntraDeviceSyncScheduledTask : ScheduledTask
    {
        public override string TaskName { get { return "Entra Device Sync"; } }
        public override bool SingleInstanceTask { get { return true; } }
        public override bool LogExceptionsOnly { get { return true; } }
        public override void InitalizeScheduledTask(DiscoDataContext database)
        {
            ScheduleTask(TriggerBuilder.Create().StartAt(DateTimeOffset.Now.AddMinutes(1)).WithSchedule(SimpleScheduleBuilder.RepeatMinutelyForever(1)));
        }
        protected override void ExecuteTask()
        {
            using (DiscoDataContext database = new DiscoDataContext())
            {
                EntraSettings settings = EntraSettings.Load(database);
                if (!settings.IsConfigured || !IsDue(database, settings, DateTime.Now)) return;
                EntraPluginLog.Write("Scheduled sync started.");
                try
                {
                    Status.UpdateStatus(10, "Synchronising Entra / Intune devices");
                        if (!EntraSyncCoordinator.TryRunScheduled(database, settings)) { Status.UpdateStatus(100, "Scheduled Entra / Intune sync skipped because another sync is running"); EntraPluginLog.Write("Scheduled sync skipped because another Entra sync is already running."); return; }
                    if (!settings.DryRun)
                    {
                        Put(database, "LastAutomaticSync", DateTime.UtcNow.ToString("o"));
                        database.SaveChanges();
                    }
                    Status.UpdateStatus(100, "Entra / Intune sync finished");
                    EntraPluginLog.Write("Scheduled sync finished successfully.");
                }
                catch (Exception ex) { EntraPluginLog.Write("Scheduled sync failed: " + EntraPluginLog.DescribeException(ex)); throw; }
            }
        }
        private static bool IsDue(DiscoDataContext database, EntraSettings settings, DateTime now)
        {
            DateTime last; DateTime.TryParse(Get(database, "LastAutomaticSync"), out last);
            int hours; bool intervalDue = int.TryParse(settings.EveryHours, out hours) && hours > 0 && (last == DateTime.MinValue || last.ToUniversalTime() <= DateTime.UtcNow.AddHours(-hours));
            bool dailyDue = settings.ParseDailyTimes().Any(t => t.Hours == now.Hour && t.Minutes == now.Minute) && Get(database, "LastDailySlot") != now.ToString("yyyyMMddHHmm");
            if (dailyDue) Put(database, "LastDailySlot", now.ToString("yyyyMMddHHmm"));
            return intervalDue || dailyDue;
        }
        private static string Get(DiscoDataContext db, string key) { ConfigurationItem i = db.ConfigurationItems.SingleOrDefault(x => x.Scope == "Plugin:SHSC.EntraDeviceSync" && x.Key == key); return i == null ? null : i.Value; }
        private static void Put(DiscoDataContext db, string key, string value) { ConfigurationItem i = db.ConfigurationItems.SingleOrDefault(x => x.Scope == "Plugin:SHSC.EntraDeviceSync" && x.Key == key); if (i == null) db.ConfigurationItems.Add(new ConfigurationItem { Scope = "Plugin:SHSC.EntraDeviceSync", Key = key, Value = value }); else i.Value = value; }
    }

    internal static class EntraPluginLog
    {
        public static void Write(string message) { Plugins.GetPlugin("SHSC.EntraDeviceSync").LogMessage("{0}", message); }
        public static string DescribeException(Exception exception)
        {
            List<string> messages = new List<string>();
            for (Exception current = exception; current != null; current = current.InnerException) messages.Add(current.GetType().Name + ": " + current.Message);
            return string.Join(" --> ", messages);
        }
    }

    internal sealed class EntraSyncProgress
    {
        public bool IsRunning; public string Mode; public string Stage; public int Completed; public int Total; public DateTime StartedUtc; public DateTime FinishedUtc; public string Error;
        public EntraSyncProgress Copy() { return (EntraSyncProgress)MemberwiseClone(); }
    }

    internal static class EntraSyncCoordinator
    {
        private const string MutexName = "SHSC.EntraDeviceSync.Sync";
        private static readonly object ProgressLock = new object();
        private static readonly EntraSyncProgress Progress = new EntraSyncProgress { Stage = "No sync has run in this application session." };

        public static EntraSyncProgress GetProgress() { lock (ProgressLock) return Progress.Copy(); }

        public static bool TryStartManual(EntraSettings settings, out string message)
        {
            Semaphore semaphore;
            if (!TryAcquire(out semaphore)) { message = "A manual or scheduled Entra sync is already running."; return false; }
            Begin("Manual");
            try
            {
                Task.Factory.StartNew(() =>
                {
                    try
                    {
                        using (DiscoDataContext database = new DiscoDataContext()) EntraSyncWorker.Run(database, settings, Report);
                        Complete("Manual sync finished successfully.");
                        EntraPluginLog.Write("Manual sync finished successfully.");
                    }
                    catch (Exception ex)
                    {
                        string error = EntraPluginLog.DescribeException(ex);
                        Fail("Manual sync failed: " + error);
                        EntraPluginLog.Write("Manual sync failed: " + error);
                    }
                    finally { semaphore.Release(); semaphore.Dispose(); }
                }, TaskCreationOptions.LongRunning);
            }
            catch { semaphore.Release(); semaphore.Dispose(); throw; }
            message = null;
            return true;
        }

        public static bool TryRunScheduled(DiscoDataContext database, EntraSettings settings)
        {
            Semaphore semaphore;
            if (!TryAcquire(out semaphore)) return false;
            Begin("Scheduled");
            try { EntraSyncWorker.Run(database, settings, Report); Complete("Scheduled sync finished successfully."); return true; }
            catch (Exception ex) { Fail("Scheduled sync failed: " + EntraPluginLog.DescribeException(ex)); throw; }
            finally { semaphore.Release(); semaphore.Dispose(); }
        }

        private static bool TryAcquire(out Semaphore semaphore)
        {
            semaphore = new Semaphore(1, 1, MutexName);
            if (semaphore.WaitOne(0)) return true;
            semaphore.Dispose(); semaphore = null; return false;
        }
        private static void Begin(string mode) { lock (ProgressLock) { Progress.IsRunning = true; Progress.Mode = mode; Progress.Stage = "Starting sync"; Progress.Completed = 0; Progress.Total = 0; Progress.StartedUtc = DateTime.UtcNow; Progress.FinishedUtc = DateTime.MinValue; Progress.Error = null; } }
        private static void Report(int completed, int total, string stage) { lock (ProgressLock) { Progress.Completed = completed; Progress.Total = total; Progress.Stage = stage; } }
        private static void Complete(string stage) { lock (ProgressLock) { Progress.IsRunning = false; Progress.Stage = stage; Progress.FinishedUtc = DateTime.UtcNow; } }
        private static void Fail(string error) { lock (ProgressLock) { Progress.IsRunning = false; Progress.Stage = error; Progress.Error = error; Progress.FinishedUtc = DateTime.UtcNow; } }
    }

    internal static class EntraSyncWorker
    {
        private const string DetailScope = "SHSC.EntraDeviceSync";
        public static void Run(DiscoDataContext database, EntraSettings settings, Action<int, int, string> progress = null)
        {
            if (progress != null) progress(0, 0, "Opening the configured certificate");
            X509Certificate2 certificate = FindCertificate(settings.CertificateThumbprint);
            if (certificate == null || !certificate.HasPrivateKey) throw new InvalidOperationException("The configured certificate was not found with a private key in LocalMachine\\My.");
            if (progress != null) progress(0, 0, "Reading Intune managed devices");
            List<ManagedDevice> cloudDevices = GraphClient.GetManagedWindowsDevices(settings, certificate); Dictionary<string, int> mappings = settings.ParseMappings(); HashSet<int> primaryUserProfileIds = settings.ParsePrimaryUserProfileIds();
            int completed = 0;
            foreach (ManagedDevice cloud in cloudDevices)
            {
                completed++;
                if (progress != null) progress(completed, cloudDevices.Count, "Processing " + (string.IsNullOrWhiteSpace(cloud.SerialNumber) ? (cloud.DeviceName ?? "an unnamed device") : cloud.SerialNumber.Trim().ToUpperInvariant()));
                if (string.IsNullOrWhiteSpace(cloud.SerialNumber)) continue;
                string serial = cloud.SerialNumber.Trim().ToUpperInvariant(); int profileId = !string.IsNullOrWhiteSpace(cloud.GroupTag) && mappings.ContainsKey(cloud.GroupTag) ? mappings[cloud.GroupTag] : settings.DeviceProfileId;
                if (profileId == 0) continue;
                if (settings.VerboseLogging) EntraPluginLog.Write("Scheduled sync processing " + serial + " from Intune device " + cloud.Id + " with Group Tag '" + (cloud.GroupTag ?? string.Empty) + "'.");
                Device device = database.Devices.Include("DeviceDetails").Include("DeviceUserAssignments").Include("AssignedUser").SingleOrDefault(d => d.SerialNumber == serial);
                if (device == null)
                {
                    DeviceProfile profile = database.DeviceProfiles.Find(profileId); DeviceModel model = database.DeviceModels.OrderBy(m => m.Id).FirstOrDefault();
                    if (profile == null || model == null) throw new InvalidOperationException("A configured device profile or a Disco device model is unavailable.");
                    device = new Device { SerialNumber = serial, DeviceProfileId = profile.Id, DeviceProfile = profile, DeviceModelId = model.Id, DeviceModel = model, CreatedDate = DateTime.Now, AllowUnauthenticatedEnrol = true, DeviceDetails = new List<DeviceDetail>() }; database.Devices.Add(device);
                }
                DeviceSyncAudit.Apply(database, device, cloud, settings.AuditUserId, settings.AddDeviceComments, false);
                AssignPrimaryUserIfEligible(database, device, cloud, primaryUserProfileIds, settings);
                StoreBitLockerRecoveryKeyCount(device, GraphClient.GetBitLockerRecoveryKeys(settings, certificate, cloud.AzureAdDeviceId));
            }
            if (progress != null) progress(cloudDevices.Count, cloudDevices.Count, settings.DryRun ? "Dry run complete - discarding pending Disco changes" : "Saving Disco changes");
            if (settings.DryRun) DiscardPendingChanges(database); else database.SaveChanges();
        }
        public static X509Certificate2 FindCertificate(string thumbprint) { using (X509Store store = new X509Store(StoreName.My, StoreLocation.LocalMachine)) { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false).Cast<X509Certificate2>().FirstOrDefault(); } }
        internal static void StoreBitLockerRecoveryKeyCount(Device device, List<BitLockerRecoveryKey> keys)
        {
            if (device.DeviceDetails == null) device.DeviceDetails = new List<DeviceDetail>();
            device.SetDetail(DetailScope, "BitLockerRecoveryKeyCount", keys.Count.ToString());
        }
        private static void DiscardPendingChanges(DiscoDataContext database)
        {
            foreach (var entry in database.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList())
            {
                if (entry.State == EntityState.Added) entry.State = EntityState.Detached;
                else if (entry.State == EntityState.Modified) entry.CurrentValues.SetValues(entry.OriginalValues);
                else if (entry.State == EntityState.Deleted) entry.State = EntityState.Unchanged;
            }
        }
        private static void AssignPrimaryUserIfEligible(DiscoDataContext database, Device device, ManagedDevice cloud, HashSet<int> profileIds, EntraSettings settings)
        {
            if (profileIds.Count == 0 || device.DecommissionedDate.HasValue || (!settings.OverwriteExistingDeviceAssignment && device.AssignedUserId != null) || !profileIds.Contains(device.DeviceProfileId) || string.IsNullOrWhiteSpace(cloud.PrimaryUserPrincipalName)) return;
            User user = FindUserByPrincipalName(database, cloud.PrimaryUserPrincipalName);
            if (user == null)
            {
                if (settings.VerboseLogging) EntraPluginLog.Write("Primary-user matching skipped for " + device.SerialNumber + ": no unique Disco user matched " + cloud.PrimaryUserPrincipalName + ".");
                return;
            }
            // UserService may return an object from its cache. Re-read it through this
            // sync's DbContext, as Disco's native Intune importer does, before making
            // the foreign-key assignment.
            user = database.Users.FirstOrDefault(u => u.UserId == user.UserId);
            if (user == null)
            {
                if (settings.VerboseLogging) EntraPluginLog.Write("Primary-user matching skipped for " + device.SerialNumber + ": the matched Disco user is no longer available in this sync context.");
                return;
            }
            if (string.Equals(device.AssignedUserId, user.UserId, StringComparison.OrdinalIgnoreCase)) return;
            bool overwritingAssignment = device.AssignedUserId != null;
            string previousAssignment = FormatAssignment(device.AssignedUser, device.AssignedUserId);
            string newAssignment = FormatAssignment(user, user.UserId);
            DeviceUserAssignment assignment = new DeviceUserAssignment { Device = device, DeviceSerialNumber = device.SerialNumber, AssignedUser = user, AssignedUserId = user.UserId, AssignedDate = DateTime.Now };
            database.DeviceUserAssignments.Add(assignment);
            device.AssignedUser = user;
            device.AssignedUserId = user.UserId;
            string assignmentAction = overwritingAssignment ? "reassigned" : "assigned";
            string message = "Entra Device Sync " + assignmentAction + " " + device.SerialNumber + " assignment: " + previousAssignment + " -> " + newAssignment;
            if (settings.AddDeviceComments)
            {
                if (database.Users.Find(settings.AuditUserId) == null) database.Users.Add(new User { UserId = settings.AuditUserId, DisplayName = "SHSC Disco Sync (Automated)" });
                database.DeviceComments.Add(new DeviceComment { DeviceSerialNumber = device.SerialNumber, TechUserId = settings.AuditUserId, Timestamp = DateTime.Now, Comments = "## Entra Device Sync\r\n\r\n" + (overwritingAssignment ? "Reassigned" : "Assigned") + " device assignment: " + previousAssignment + " -> " + newAssignment });
            }
            EntraPluginLog.Write(message);
        }
        private static string FormatAssignment(User user, string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return "(unassigned)";
            return string.IsNullOrWhiteSpace(user == null ? null : user.DisplayName) ? "[" + userId + "]" : user.DisplayName + " [" + userId + "]";
        }
        private static User FindUserByPrincipalName(DiscoDataContext database, string principalName)
        {
            string upn = principalName.Trim();
            User user = database.Users.FirstOrDefault(u => u.UserPrincipalName == upn);
            try { User activeDirectoryUser; if (UserService.TryGetUserByUserPrincipalName(upn, database, false, out activeDirectoryUser)) user = activeDirectoryUser; }
            catch { }
            if (user != null) return user;
            List<User> matches = database.UserDetails.Where(d => d.Scope == "Details" && (d.Key.StartsWith("Email Address") || d.Key.StartsWith("Department Email")) && d.Value == upn).Select(d => d.User).Distinct().ToList();
            return matches.Count == 1 ? matches[0] : null;
        }
    }

    internal static class DeviceSyncAudit
    {
        private const string Scope = "SHSC.EntraDeviceSync";
        public static bool Apply(DiscoDataContext database, Device device, ManagedDevice cloud, string auditUserId, bool addDeviceComments, bool created)
        {
            if (addDeviceComments) EnsureAuditUser(database, auditUserId);
            if (device.DeviceDetails == null) device.DeviceDetails = new List<DeviceDetail>();
            List<string> changes = new List<string>();
            UpdateDiscoDeviceName(device, cloud.DeviceName, changes);
            Change(device, changes, "IntuneDeviceId", cloud.Id); Change(device, changes, "EntraDeviceId", cloud.AzureAdDeviceId);
            // Intune's last-sync value is heartbeat telemetry. Keep it current without
            // creating a device comment or log entry every time Intune checks in.
            device.SetDetail(Scope, "LastSyncDateTime", FormatIntuneCheckin(cloud.LastSyncDateTime));
            Change(device, changes, "GroupTag", cloud.GroupTag);
            device.SetDetail(Scope, "DeviceName", string.IsNullOrWhiteSpace(cloud.DeviceName) ? null : cloud.DeviceName);
            Change(device, changes, "OSVersion", cloud.OsVersion); Change(device, changes, "Manufacturer", cloud.Manufacturer); Change(device, changes, "Model", cloud.Model);
            if (created) changes.Insert(0, "Created Disco device record");
            if (changes.Count == 0) return false;
            string message = "Entra Device Sync changed " + device.SerialNumber + ": " + string.Join("; ", changes);
            if (addDeviceComments) database.DeviceComments.Add(new DeviceComment { DeviceSerialNumber = device.SerialNumber, TechUserId = auditUserId, Timestamp = DateTime.Now, Comments = "## Entra Device Sync\r\n\r\n" + string.Join("\r\n", changes) });
            // Disco 2.6's no-argument LogMessage overload allocates too few log fields.
            // Supplying an argument selects the safe host overload.
            Plugins.GetPlugin("SHSC.EntraDeviceSync").LogMessage("{0}", message);
            return true;
        }
        private static void Change(Device device, List<string> changes, string key, string value)
        {
            string next = string.IsNullOrWhiteSpace(value) ? null : value; string previous = device.DeviceDetails.GetDetail(Scope, key);
            if (string.Equals(previous, next, StringComparison.Ordinal)) return;
            device.SetDetail(Scope, key, next); changes.Add(key + ": " + (previous ?? "(empty)") + " -> " + (next ?? "(empty)"));
        }
        private static string FormatIntuneCheckin(string value)
        {
            DateTimeOffset checkin;
            if (!DateTimeOffset.TryParse(value, out checkin)) return string.IsNullOrWhiteSpace(value) ? null : value;
            return checkin.ToLocalTime().ToString("dddd, d MMMM yyyy h:mm tt");
        }
        private static void UpdateDiscoDeviceName(Device device, string intuneDeviceName, List<string> changes)
        {
            if (string.IsNullOrWhiteSpace(intuneDeviceName)) return;
            string nextName = intuneDeviceName.Trim();
            string currentName = device.ComputerName;
            if (string.Equals(currentName, nextName, StringComparison.OrdinalIgnoreCase)) return;
            string domain = device.ComputerDomainName;
            device.DeviceDomainId = string.IsNullOrWhiteSpace(domain) ? nextName : domain + "\\" + nextName;
            changes.Add("Disco device name: " + (currentName ?? "(empty)") + " -> " + nextName);
        }
        private static void EnsureAuditUser(DiscoDataContext database, string auditUserId)
        {
            if (database.Users.Find(auditUserId) != null) return;
            database.Users.Add(new User { UserId = auditUserId, DisplayName = "SHSC Disco Sync (Automated)" });
            Plugins.GetPlugin("SHSC.EntraDeviceSync").LogMessage("Created local Disco audit user {0} for Entra sync comments.", auditUserId);
        }
    }

    public sealed class EntraDeviceSyncWebHandler : PluginWebHandlerController
    {
        private const string DetailScope = "SHSC.EntraDeviceSync";
        [HttpGet, DiscoAuthorize(Claims.Device.Actions.EnrolDevices)]
        public ActionResult Index() { return Content(RenderHome(null), "text/html"); }

        [HttpGet, DiscoAuthorize(Claims.Device.Actions.EnrolDevices)]
        public ActionResult DownloadSetupScript() { return File(Encoding.UTF8.GetBytes(SetupScript), "text/plain", "Setup-SHSCEntraDeviceSync.ps1"); }

        [HttpPost, ValidateAntiForgeryToken, DiscoAuthorize(Claims.Device.Actions.EnrolDevices)]
        public ActionResult SyncNow()
        {
            EntraSettings settings = EntraSettings.Load(Database);
            if (!settings.IsConfigured) return Content(RenderHome("Configure the tenant, application, certificate and device profile before synchronising."), "text/html");
            string message;
            if (!EntraSyncCoordinator.TryStartManual(settings, out message)) return Content(RenderHome(message), "text/html");
            EntraPluginLog.Write("Manual sync started.");
            return Content(RenderHome("Manual sync started."), "text/html");
        }

        [HttpGet, DiscoAuthorize(Claims.Device.Actions.EnrolDevices)]
        public ActionResult SyncStatus()
        {
            EntraSyncProgress progress = EntraSyncCoordinator.GetProgress();
            return Json(new { running = progress.IsRunning, mode = progress.Mode, stage = progress.Stage, completed = progress.Completed, total = progress.Total, started = progress.StartedUtc == DateTime.MinValue ? null : progress.StartedUtc.ToLocalTime().ToString("dddd, d MMMM yyyy h:mm tt"), finished = progress.FinishedUtc == DateTime.MinValue ? null : progress.FinishedUtc.ToLocalTime().ToString("dddd, d MMMM yyyy h:mm tt"), error = progress.Error }, JsonRequestBehavior.AllowGet);
        }

        [HttpPost, ValidateAntiForgeryToken, DiscoAuthorize(Claims.Device.Actions.EnrolDevices)]
        public ActionResult CleanupPluginComments(bool confirmCleanup)
        {
            if (!confirmCleanup) return Content(RenderHome("Tick the confirmation box before removing plug-in comments."), "text/html");
            EntraSettings settings = EntraSettings.Load(Database);
            List<DeviceComment> comments = Database.DeviceComments.Where(c => c.TechUserId == settings.AuditUserId && (c.Comments.StartsWith("## SHSC Entra Device Sync") || c.Comments.StartsWith("## Entra Device Sync"))).ToList();
            foreach (DeviceComment comment in comments) Database.DeviceComments.Remove(comment);
            Database.SaveChanges();
            Plugins.GetPlugin("SHSC.EntraDeviceSync").LogMessage("{0}", "Removed " + comments.Count + " Entra Device Sync device comment(s).");
            return Content(RenderHome("Removed " + comments.Count + " Entra Device Sync device comment(s)."), "text/html");
        }

        [HttpGet, DiscoAuthorize(Claims.Device.Show)]
        public ActionResult BitLockerRecovery(string serial)
        {
            Device device = Database.Devices.Include("DeviceDetails").SingleOrDefault(d => d.SerialNumber == serial);
            if (device == null) return HttpNotFound();
            string entraId = device.DeviceDetails.GetDetail("SHSC.EntraDeviceSync", "EntraDeviceId");
            if (string.IsNullOrWhiteSpace(entraId)) return Content("<p>No Entra recovery keys are recorded for this device.</p>", "text/html");
            EntraSettings settings = EntraSettings.Load(Database);
            try
            {
                List<BitLockerRecoveryKey> keys = GraphClient.GetBitLockerRecoveryKeys(settings, FindCertificate(settings.CertificateThumbprint), entraId);
                StringBuilder h = new StringBuilder("<table><thead><tr><th>Added</th><th>Recovery Id</th><th>Recovery Password</th><th>Volume</th></tr></thead><tbody>");
                foreach (BitLockerRecoveryKey key in keys) h.Append("<tr><td>").Append(HttpUtility.HtmlEncode(key.CreatedDateTime)).Append("</td><td>").Append(HttpUtility.HtmlEncode(key.Id)).Append("</td><td><a href='#' class='entra-key' data-id='").Append(HttpUtility.HtmlAttributeEncode(key.Id)).Append("'>Display Password</a></td><td>").Append(HttpUtility.HtmlEncode(key.VolumeType)).Append("</td></tr>");
                h.Append("</tbody></table><script>$('.entra-key').click(function(e){e.preventDefault();var a=$(this);$.get('" + HttpUtility.JavaScriptStringEncode(PluginUrl("BitLockerPassword")) + "',{serial:'" + HttpUtility.JavaScriptStringEncode(serial) + "',id:a.data('id')},function(x){a.replaceWith($('<span/>').attr('data-clipboard','').text(x));});});</script>");
                return Content(h.ToString(), "text/html");
            }
            catch { return Content("<p class='error'>Unable to retrieve Entra recovery-key metadata.</p>", "text/html"); }
        }

        [HttpGet, DiscoAuthorize(Claims.Device.Show)]
        public ActionResult BitLockerPassword(string serial, string id)
        {
            Device device = Database.Devices.Include("DeviceDetails").SingleOrDefault(d => d.SerialNumber == serial); if (device == null) return HttpNotFound();
            string entraId = device.DeviceDetails.GetDetail(DetailScope, "EntraDeviceId");
            if (string.IsNullOrWhiteSpace(entraId) || string.IsNullOrWhiteSpace(id)) return new HttpStatusCodeResult(400);
            EntraSettings settings = EntraSettings.Load(Database);
            try
            {
                X509Certificate2 certificate = FindCertificate(settings.CertificateThumbprint);
                if (!GraphClient.GetBitLockerRecoveryKeys(settings, certificate, entraId).Any(k => string.Equals(k.Id, id, StringComparison.OrdinalIgnoreCase))) return new HttpStatusCodeResult(404);
                return Content(GraphClient.GetBitLockerRecoveryPassword(settings, certificate, id), "text/plain");
            }
            catch { return new HttpStatusCodeResult(500); }
        }

        [HttpGet, DiscoAuthorize(Claims.Device.Show)]
        public ActionResult EntraLaps(string serial)
        {
            Device device = Database.Devices.Include("DeviceDetails").SingleOrDefault(d => d.SerialNumber == serial);
            if (device == null) return HttpNotFound();
            string entraId = device.DeviceDetails.GetDetail(DetailScope, "EntraDeviceId");
            if (string.IsNullOrWhiteSpace(entraId)) return Content("<p>No Entra device ID is recorded for this device.</p>", "text/html");
            try
            {
                EntraLapsCredentialInfo info = GraphClient.GetEntraLapsCredentialInfo(EntraSettings.Load(Database), FindCertificate(EntraSettings.Load(Database).CertificateThumbprint), entraId);
                if (info == null) return Content("<p>No Microsoft Entra LAPS password is recorded for this device.</p>", "text/html");
                StringBuilder h = new StringBuilder("<div style='text-align:center;padding:18px'><a href='#' class='entra-laps-reveal' style='display:block;border:1px dashed #bbb;padding:14px;font-size:22px;text-decoration:none'>Reveal Password</a><p>Microsoft Entra LAPS | Last backed up ").Append(HttpUtility.HtmlEncode(info.LastBackupDateTime)).Append(" | Refreshes ").Append(HttpUtility.HtmlEncode(info.RefreshDateTime)).Append("</p></div>");
                h.Append("<script>$('.entra-laps-reveal').click(function(e){e.preventDefault();var a=$(this);$.get('").Append(HttpUtility.JavaScriptStringEncode(PluginUrl("EntraLapsPassword"))).Append("',{serial:'").Append(HttpUtility.JavaScriptStringEncode(serial)).Append("'},function(x){a.replaceWith($('<span/>').css({'font-family':'monospace','font-size':'22px'}).text(x));});});</script>");
                return Content(h.ToString(), "text/html");
            }
            catch (Exception ex) { return Content("<p class='error'>Unable to retrieve Microsoft Entra LAPS metadata: " + HttpUtility.HtmlEncode(ex.GetType().Name + ": " + ex.Message) + "</p>", "text/html"); }
        }

        [HttpGet, DiscoAuthorize(Claims.Device.Show)]
        public ActionResult EntraLapsPassword(string serial)
        {
            Device device = Database.Devices.Include("DeviceDetails").SingleOrDefault(d => d.SerialNumber == serial);
            if (device == null) return HttpNotFound();
            string entraId = device.DeviceDetails.GetDetail(DetailScope, "EntraDeviceId");
            if (string.IsNullOrWhiteSpace(entraId)) return new HttpStatusCodeResult(400);
            EntraSettings settings = EntraSettings.Load(Database);
            try { return Content(GraphClient.GetEntraLapsPassword(settings, FindCertificate(settings.CertificateThumbprint), entraId), "text/plain"); }
            catch (Exception ex) { return Content("Unable to retrieve Microsoft Entra LAPS password: " + ex.GetType().Name + ": " + ex.Message, "text/plain"); }
        }

        [HttpGet, DiscoAuthorize(Claims.Device.Show)]
        public ActionResult EntraAdminLogin(string serial)
        {
            Device device = Database.Devices.Include("DeviceDetails").SingleOrDefault(d => d.SerialNumber == serial);
            if (device == null) return HttpNotFound();
            EntraSettings settings = EntraSettings.Load(Database);
            if (string.IsNullOrWhiteSpace(settings.EntraAdminAccountName) || string.IsNullOrWhiteSpace(settings.DeviceCertificateRootThumbprint)) return Content("<p class='error'>Configure the Entra administrator-login companion before using it.</p>", "text/html");
            PendingLogin pending;
            try { pending = EntraAdminLoginTransactions.CheckIn(serial, device.DeviceDetails.GetDetail(DetailScope, "DeviceName"), null); }
            catch (Exception ex) { return Content("<p class='error'>Unable to start administrator login: " + HttpUtility.HtmlEncode(ex.Message) + "</p>", "text/html"); }
            StringBuilder html = new StringBuilder("<div style='padding:16px'><p>Enter the four-digit code shown by the EntraSync client on this device. This request expires ").Append(HttpUtility.HtmlEncode(pending.ExpiresUtc.ToLocalTime().ToString("h:mm tt"))).Append(".</p><form method='post' action='").Append(HttpUtility.HtmlAttributeEncode(PluginUrl("ApproveEntraAdminLogin"))).Append("'>").Append(AntiForgery.GetHtml().ToHtmlString()).Append("<input type='hidden' name='serial' value='").Append(HttpUtility.HtmlAttributeEncode(serial)).Append("'><label for='pin'>Code</label> <input id='pin' name='pin' maxlength='4' pattern='[0-9]{4}' autocomplete='off'><button type='submit'>Approve login</button></form></div>");
            return Content(html.ToString(), "text/html");
        }

        [HttpPost, ValidateAntiForgeryToken, DiscoAuthorize(Claims.Device.Show)]
        public ActionResult ApproveEntraAdminLogin(string serial, string pin)
        {
            try { PendingLogin pending = EntraAdminLoginTransactions.Approve(serial, pin); EntraPluginLog.Write("Entra administrator login approved for " + serial + "; expires " + pending.ExpiresUtc.ToString("o") + "."); return Content("<p>Login approved. The enrolled client has until " + HttpUtility.HtmlEncode(pending.ExpiresUtc.ToLocalTime().ToString("h:mm tt")) + " to consume this one-time approval.</p>", "text/html"); }
            catch (Exception ex) { return Content("<p class='error'>" + HttpUtility.HtmlEncode(ex.Message) + "</p>", "text/html"); }
        }

        // This endpoint deliberately has no Disco user authorization filter: it is
        // authenticated by the signed machine-certificate proof below. Do not add
        // an anti-forgery filter; LogonUI has no Disco browser session or cookie.
        [HttpPost]
        public ActionResult EntraAdminLoginClient()
        {
            try
            {
                JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
                EntraAdminLoginClientRequest request;
                using (StreamReader reader = new StreamReader(ControllerContext.HttpContext.Request.InputStream, Encoding.UTF8)) request = serializer.Deserialize<EntraAdminLoginClientRequest>(reader.ReadToEnd());
                if (request == null || request.Proof == null || string.IsNullOrWhiteSpace(request.Operation)) throw new InvalidOperationException("A signed client request is required.");

                EntraSettings settings = EntraSettings.Load(Database);
                if (string.IsNullOrWhiteSpace(settings.EntraAdminAccountName) || string.IsNullOrWhiteSpace(settings.DeviceCertificateRootThumbprint)) throw new InvalidOperationException("The Entra administrator-login companion is not configured.");
                EntraAdminLoginCertificatePolicy policy = new EntraAdminLoginCertificatePolicy { TrustedRootThumbprint = settings.DeviceCertificateRootThumbprint, ExpectedCommonNameSuffix = settings.DeviceCertificateCommonNameSuffix, ExpectedTemplateName = settings.DeviceCertificateTemplateName };
                X509Certificate2 certificate = policy.Validate(request.Proof, TimeSpan.FromMinutes(2));
                Device device = Database.Devices.Include("DeviceDetails").SingleOrDefault(d => d.SerialNumber == request.Proof.SerialNumber);
                if (device == null || string.IsNullOrWhiteSpace(device.DeviceDetails.GetDetail(DetailScope, "EntraDeviceId"))) throw new InvalidOperationException("This device is not enrolled for Entra administrator login.");
                string registeredName = device.DeviceDetails.GetDetail(DetailScope, "DeviceName");
                if (string.IsNullOrWhiteSpace(registeredName) || !string.Equals(registeredName, request.Proof.DeviceName, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("The device proof does not match the enrolled device name.");

                if (string.Equals(request.Operation, "CheckIn", StringComparison.OrdinalIgnoreCase))
                {
                    PendingLogin pending = EntraAdminLoginTransactions.CheckIn(device.SerialNumber, registeredName, null, certificate.Thumbprint);
                    return ClientJson(new EntraAdminLoginClientResponse { Status = "Pending", Pin = pending.Pin });
                }
                if (!string.Equals(request.Operation, "Consume", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unsupported client operation.");

                PendingLogin approved;
                if (!EntraAdminLoginTransactions.TryConsume(device.SerialNumber, certificate.Thumbprint, out approved)) return ClientJson(new EntraAdminLoginClientResponse { Status = "Pending" });
                string password = GraphClient.GetEntraLapsPassword(settings, FindCertificate(settings.CertificateThumbprint), device.DeviceDetails.GetDetail(DetailScope, "EntraDeviceId"));
                byte[] encrypted;
                using (RSA rsa = certificate.GetRSAPublicKey())
                {
                    if (rsa == null) throw new InvalidOperationException("The device certificate has no RSA public key.");
                    encrypted = rsa.Encrypt(Encoding.UTF8.GetBytes(password), RSAEncryptionPadding.OaepSHA1);
                }
                EntraPluginLog.Write("Entra administrator login credential released for " + device.SerialNumber + ".");
                return ClientJson(new EntraAdminLoginClientResponse { Status = "Approved", AccountName = settings.EntraAdminAccountName, EncryptedPasswordBase64 = Convert.ToBase64String(encrypted) });
            }
            catch (Exception ex)
            {
                EntraPluginLog.Write("Entra administrator-login client request failed: " + ex.GetType().Name + ".");
                return ClientJson(new EntraAdminLoginClientResponse { Status = "Error", Error = "The administrator-login request could not be completed." });
            }
        }

        private ActionResult ClientJson(EntraAdminLoginClientResponse response) { return Json(response, JsonRequestBehavior.DenyGet); }

        private static X509Certificate2 FindCertificate(string thumbprint)
        {
            using (X509Store store = new X509Store(StoreName.My, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                return store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false).Cast<X509Certificate2>().FirstOrDefault();
            }
        }
        private string RenderHome(string message)
        {
            EntraSettings s = EntraSettings.Load(Database); StringBuilder h = Start("Entra Device Sync");
            if (!string.IsNullOrEmpty(message)) h.Append("<p class='error'>").Append(HttpUtility.HtmlEncode(message)).Append("</p>");
            h.Append("<p>Imports Windows devices from Intune by serial number and records the Intune last-sync time as a plug-in device detail. It does not change Disco's Active Directory last-network-logon value.</p>")
             .Append("<p><a href='").Append(HttpUtility.HtmlAttributeEncode(PluginUrl("DownloadSetupScript"))).Append("'>Download Entra setup script</a></p>");
            if (!s.IsConfigured) h.Append("<p class='error'>Connection is not configured. <a href='/Config/Plugins/SHSC.EntraDeviceSync'>Configure it</a>.</p>");
            else
            {
                EntraSyncProgress progress = EntraSyncCoordinator.GetProgress();
                h.Append("<p>Configured for synchronisation. <a href='/Config/Plugins/SHSC.EntraDeviceSync'>Change configuration</a>.</p><div id='entra-sync-progress' style='display:").Append(progress.IsRunning ? "block" : "none").Append(";margin:1em 0;padding:10px;border:1px solid #8ab;background:#eef'><strong id='entra-sync-stage'></strong><div style='height:16px;background:#d6d6d6;margin-top:7px'><div id='entra-sync-bar' style='height:16px;width:0;background:#3d7fb1'></div></div><span id='entra-sync-count'></span></div><form method='post' action='").Append(HttpUtility.HtmlAttributeEncode(PluginUrl("SyncNow"))).Append("'>").Append(AntiForgery.GetHtml().ToHtmlString()).Append("<button type='submit'").Append(progress.IsRunning ? " disabled='disabled'" : string.Empty).Append(">Sync now</button></form><script>(function(){var u='").Append(HttpUtility.JavaScriptStringEncode(PluginUrl("SyncStatus"))).Append("';function p(){$.getJSON(u,function(x){var b=$('#entra-sync-progress');if(x.running||x.finished||x.error){b.show();$('#entra-sync-stage').text((x.mode?x.mode+' sync: ':'')+(x.stage||''));var q=x.total?Math.round(100*x.completed/x.total):0;$('#entra-sync-bar').css('width',q+'%');$('#entra-sync-count').text(x.total?' '+x.completed+' of '+x.total:'');}if(x.running){setTimeout(p,1500);}});}p();})();</script><hr><form method='post' action='").Append(HttpUtility.HtmlAttributeEncode(PluginUrl("CleanupPluginComments"))).Append(AntiForgery.GetHtml().ToHtmlString()).Append("<label><input type='checkbox' name='confirmCleanup' value='true'> Remove all device comments created by Entra Device Sync</label><br><button type='submit'>Remove plug-in comments</button></form>");
            }
            return End(h);
        }
        private string RenderResults(List<SyncResult> results, int queried) { StringBuilder h = Start("Entra device sync results"); h.Append("<p>Intune returned ").Append(queried).Append(" Windows device(s).</p><table><thead><tr><th>Serial number / name</th><th>Result</th></tr></thead><tbody>"); foreach (SyncResult r in results) h.Append("<tr><td>").Append(HttpUtility.HtmlEncode(r.Key)).Append("</td><td>").Append(HttpUtility.HtmlEncode(r.Message)).Append("</td></tr>"); h.Append("</tbody></table><p><a href='").Append(HttpUtility.HtmlAttributeEncode(PluginUrl("Index"))).Append("'>Back</a></p>"); return End(h); }
        private string PluginUrl(string action) { return Url.RouteUrl("Plugin", new { PluginId = Manifest.Id, PluginAction = action }); }
        private static StringBuilder Start(string title) { return new StringBuilder("<div style='max-width:950px;margin:20px auto;font-family:Arial,sans-serif'><h1>").Append(HttpUtility.HtmlEncode(title)).Append("</h1><style>table{border-collapse:collapse;width:100%;margin:1em 0}th,td{border:1px solid #ccc;padding:7px;text-align:left}.error{color:#a00;font-weight:bold}button{padding:8px 14px}</style>"); }
        private static string End(StringBuilder h) { return h.Append("</div>").ToString(); }
        private sealed class SyncResult { public string Key; public string Message; public SyncResult(string key, string message) { Key = key; Message = message; } }

        private const string SetupScript = @"# Run this script as Administrator on the Disco web server.
# Requires Microsoft.Graph PowerShell. It opens an interactive Microsoft sign-in window.
[CmdletBinding()]
param([string]$DisplayName = 'SHSC Disco Entra Device Sync', [string]$ExistingClientId)
$ErrorActionPreference = 'Stop'
if (-not (Get-Module -ListAvailable Microsoft.Graph.Applications)) { throw 'Install the Microsoft.Graph PowerShell SDK first: Install-Module Microsoft.Graph -Scope AllUsers' }
$graphAppId = '00000003-0000-0000-c000-000000000000'
Connect-MgGraph -Scopes 'Application.ReadWrite.All','AppRoleAssignment.ReadWrite.All','Application.Read.All' -NoWelcome
$graph = Get-MgServicePrincipal -Filter ""appId eq '$graphAppId'""
$roleValues = 'DeviceManagementManagedDevices.Read.All','DeviceManagementServiceConfig.Read.All','Device.Read.All','BitlockerKey.Read.All','DeviceLocalCredential.Read.All'
$roles = foreach ($roleValue in $roleValues) { $role = $graph.AppRoles | Where-Object { $_.Value -eq $roleValue -and $_.AllowedMemberTypes -contains 'Application' }; if (-not $role) { throw ""Microsoft Graph application role not found: $roleValue"" }; $role }
$required = @{ resourceAppId = $graphAppId; resourceAccess = @($roles | ForEach-Object { @{ id = $_.Id; type = 'Role' } }) }
if ($ExistingClientId) {
  $application = Get-MgApplication -Filter ""appId eq '$ExistingClientId'""
  $servicePrincipal = Get-MgServicePrincipal -Filter ""appId eq '$ExistingClientId'""
  if (-not $application -or -not $servicePrincipal) { throw ""No application registration and service principal were found for $ExistingClientId."" }
  Update-MgApplication -ApplicationId $application.Id -RequiredResourceAccess @($required)
} else {
  $cert = New-SelfSignedCertificate -Subject ('CN=' + $DisplayName) -CertStoreLocation 'Cert:\LocalMachine\My' -KeyAlgorithm RSA -KeyLength 2048 -KeyExportPolicy NonExportable -KeyUsage DigitalSignature -Type Custom -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.2')
  $keyCredential = @{ type = 'AsymmetricX509Cert'; usage = 'Verify'; key = $cert.RawData; displayName = $DisplayName }
  $application = New-MgApplication -DisplayName $DisplayName -KeyCredentials @($keyCredential) -RequiredResourceAccess @($required)
  $servicePrincipal = New-MgServicePrincipal -AppId $application.AppId
}
$assignments = Get-MgServicePrincipalAppRoleAssignment -ServicePrincipalId $servicePrincipal.Id -All
foreach ($role in $roles) {
  if (-not ($assignments | Where-Object { $_.ResourceId -eq $graph.Id -and $_.AppRoleId -eq $role.Id })) {
    $assignment = @{ principalId = $servicePrincipal.Id; resourceId = $graph.Id; appRoleId = $role.Id }
    New-MgServicePrincipalAppRoleAssignment -ServicePrincipalId $servicePrincipal.Id -BodyParameter $assignment | Out-Null
  }
}
$assignments = Get-MgServicePrincipalAppRoleAssignment -ServicePrincipalId $servicePrincipal.Id -All
$missing = $roles | Where-Object { $role = $_; -not ($assignments | Where-Object { $_.ResourceId -eq $graph.Id -and $_.AppRoleId -eq $role.Id }) }
if ($missing) { throw ('Application permissions were not granted: ' + ($missing.Value -join ', ')) }
$context = Get-MgContext
Write-Host ''
Write-Host 'Copy these values into Disco > Config > Plugins > Entra Device Sync:' -ForegroundColor Green
[pscustomobject]@{ TenantId = $context.TenantId; ClientId = $application.AppId; CertificateThumbprint = if ($cert) { $cert.Thumbprint } else { 'Existing certificate - retain the configured thumbprint' }; CertificateStore = 'LocalMachine\My' } | Format-List
Write-Host 'The certificate private key remains on this server. Do not export it.' -ForegroundColor Yellow
Disconnect-MgGraph | Out-Null
";
    }

    internal sealed class ManagedDevice { public string Id; public string DeviceName; public string SerialNumber; public string AzureAdDeviceId; public string PrimaryUserPrincipalName; public string LastSyncDateTime; public string GroupTag; public string Manufacturer; public string Model; public string OsVersion; }
    internal sealed class BitLockerRecoveryKey { public string Id; public string CreatedDateTime; public string VolumeType; }
    internal sealed class EntraLapsCredentialInfo { public string Id; public string LastBackupDateTime; public string RefreshDateTime; }
    internal static class GraphClient
    {
        public static List<ManagedDevice> GetManagedWindowsDevices(EntraSettings settings, X509Certificate2 certificate)
        {
            string accessToken = Token(settings, certificate); List<ManagedDevice> devices = new List<ManagedDevice>(); Dictionary<string, string> groupTags = GetAutopilotGroupTags(accessToken);
            string url = "https://graph.microsoft.com/v1.0/deviceManagement/managedDevices?$select=id,deviceName,serialNumber,azureADDeviceId,userPrincipalName,lastSyncDateTime,manufacturer,model,osVersion,operatingSystem&$filter=operatingSystem%20eq%20'Windows'";
            JavaScriptSerializer json = new JavaScriptSerializer();
            while (!string.IsNullOrWhiteSpace(url))
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url); request.Headers[HttpRequestHeader.Authorization] = "Bearer " + accessToken; request.Accept = "application/json";
                Dictionary<string, object> page = GetJson(request, json);
                object raw; if (page.TryGetValue("value", out raw)) foreach (object record in (IEnumerable)raw) { Dictionary<string, object> r = (Dictionary<string, object>)record; string serial = Value(r, "serialNumber"); devices.Add(new ManagedDevice { Id = Value(r, "id"), DeviceName = Value(r, "deviceName"), SerialNumber = serial, AzureAdDeviceId = Value(r, "azureADDeviceId"), PrimaryUserPrincipalName = Value(r, "userPrincipalName"), LastSyncDateTime = Value(r, "lastSyncDateTime"), GroupTag = !string.IsNullOrWhiteSpace(serial) && groupTags.ContainsKey(serial) ? groupTags[serial] : null, Manufacturer = Value(r, "manufacturer"), Model = Value(r, "model"), OsVersion = Value(r, "osVersion") }); }
                url = Value(page, "@odata.nextLink");
            }
            // Intune can retain an older co-managed record alongside the current Intune
            // record for the same physical serial number. Only process the newest record
            // so stale names, IDs and OS versions cannot overwrite current data.
            return devices.Where(d => !string.IsNullOrWhiteSpace(d.SerialNumber))
                .GroupBy(d => d.SerialNumber.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(d => ParseGraphDate(d.LastSyncDateTime)).First()).ToList();
        }
        private static DateTime ParseGraphDate(string value) { DateTime parsed; return DateTime.TryParse(value, out parsed) ? parsed.ToUniversalTime() : DateTime.MinValue; }
        public static List<BitLockerRecoveryKey> GetBitLockerRecoveryKeys(EntraSettings settings, X509Certificate2 certificate, string entraDeviceId)
        {
            List<BitLockerRecoveryKey> keys = new List<BitLockerRecoveryKey>();
            if (string.IsNullOrWhiteSpace(entraDeviceId)) return keys;
            string accessToken = Token(settings, certificate);
            string filter = "deviceId eq '" + entraDeviceId.Replace("'", "''") + "'";
            string url = "https://graph.microsoft.com/v1.0/informationProtection/bitlocker/recoveryKeys?$filter=" + HttpUtility.UrlEncode(filter);
            JavaScriptSerializer json = new JavaScriptSerializer();
            while (!string.IsNullOrWhiteSpace(url))
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url); request.Headers[HttpRequestHeader.Authorization] = "Bearer " + accessToken; request.Accept = "application/json"; request.UserAgent = "SHSC-EntraDeviceSync/0.3.14.0";
                Dictionary<string, object> page = GetJson(request, json);
                object raw;
                if (page.TryGetValue("value", out raw)) foreach (object record in (IEnumerable)raw)
                {
                    Dictionary<string, object> r = (Dictionary<string, object>)record;
                    keys.Add(new BitLockerRecoveryKey { Id = Value(r, "id"), CreatedDateTime = Value(r, "createdDateTime"), VolumeType = BitLockerVolumeType(Value(r, "volumeType")) });
                }
                url = Value(page, "@odata.nextLink");
            }
            return keys;
        }
        public static string GetBitLockerRecoveryPassword(EntraSettings settings, X509Certificate2 certificate, string id)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("A recovery-key ID is required.", "id");
            string accessToken = Token(settings, certificate);
            string url = "https://graph.microsoft.com/v1.0/informationProtection/bitlocker/recoveryKeys/" + Uri.EscapeDataString(id) + "?$select=key";
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url); request.Headers[HttpRequestHeader.Authorization] = "Bearer " + accessToken; request.Accept = "application/json"; request.UserAgent = "SHSC-EntraDeviceSync/0.3.14.0";
            return Value(GetJson(request, new JavaScriptSerializer()), "key");
        }
        public static EntraLapsCredentialInfo GetEntraLapsCredentialInfo(EntraSettings settings, X509Certificate2 certificate, string entraDeviceId)
        {
            if (string.IsNullOrWhiteSpace(entraDeviceId)) return null;
            string accessToken = Token(settings, certificate);
            string url = "https://graph.microsoft.com/v1.0/directory/deviceLocalCredentials/" + Uri.EscapeDataString(entraDeviceId);
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url); request.Headers[HttpRequestHeader.Authorization] = "Bearer " + accessToken; request.Accept = "application/json"; request.UserAgent = "SHSC-EntraDeviceSync/0.3.19.0";
            Dictionary<string, object> response = GetJson(request, new JavaScriptSerializer());
            return new EntraLapsCredentialInfo { Id = Value(response, "id"), LastBackupDateTime = FormatGraphDate(Value(response, "lastBackupDateTime")), RefreshDateTime = FormatGraphDate(Value(response, "refreshDateTime")) };
        }
        public static string GetEntraLapsPassword(EntraSettings settings, X509Certificate2 certificate, string entraDeviceId)
        {
            if (string.IsNullOrWhiteSpace(entraDeviceId)) throw new ArgumentException("An Entra device ID is required.", "entraDeviceId");
            string accessToken = Token(settings, certificate);
            string url = "https://graph.microsoft.com/v1.0/directory/deviceLocalCredentials/" + Uri.EscapeDataString(entraDeviceId) + "?$select=credentials";
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url); request.Headers[HttpRequestHeader.Authorization] = "Bearer " + accessToken; request.Accept = "application/json"; request.UserAgent = "SHSC-EntraDeviceSync/0.3.18.0";
            Dictionary<string, object> response = GetJson(request, new JavaScriptSerializer()); object raw;
            if (!response.TryGetValue("credentials", out raw)) throw new InvalidOperationException("Microsoft Entra did not return a LAPS credential.");
            Dictionary<string, object> selected = ((IEnumerable)raw).Cast<object>().Select(x => (Dictionary<string, object>)x).OrderByDescending(x => ParseGraphDate(Value(x, "backupDateTime"))).FirstOrDefault();
            if (selected == null || string.IsNullOrWhiteSpace(Value(selected, "passwordBase64"))) throw new InvalidOperationException("Microsoft Entra did not return a LAPS password.");
            return DecodeLapsPassword(Convert.FromBase64String(Value(selected, "passwordBase64")));
        }
        private static string DecodeLapsPassword(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return string.Empty;
            int oddNulls = 0;
            for (int i = 1; i < bytes.Length; i += 2) if (bytes[i] == 0) oddNulls++;
            return bytes.Length % 2 == 0 && oddNulls * 4 >= (bytes.Length / 2) * 3 ? Encoding.Unicode.GetString(bytes) : Encoding.UTF8.GetString(bytes);
        }
        private static string FormatGraphDate(string value) { DateTimeOffset parsed; return DateTimeOffset.TryParse(value, out parsed) ? parsed.ToLocalTime().ToString("dddd, d MMMM yyyy h:mm tt") : value; }
        private static string BitLockerVolumeType(string value)
        {
            if (value == "1") return "Operating system";
            if (value == "2") return "Fixed data";
            if (value == "3") return "Removable data";
            return "Unknown";
        }
        private static Dictionary<string, string> GetAutopilotGroupTags(string accessToken)
        {
            // Intune's Autopilot service has returned HTTP 500 for this tenant when the
            // otherwise-optional $select projection is supplied. Fetching the normal
            // representation is less efficient but avoids relying on that projection.
            Dictionary<string, string> results = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); string url = "https://graph.microsoft.com/v1.0/deviceManagement/windowsAutopilotDeviceIdentities"; JavaScriptSerializer json = new JavaScriptSerializer();
            while (!string.IsNullOrWhiteSpace(url))
            {
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url); request.Headers[HttpRequestHeader.Authorization] = "Bearer " + accessToken; request.Accept = "application/json";
                Dictionary<string, object> page = GetJson(request, json);
                object raw; if (page.TryGetValue("value", out raw)) foreach (object record in (IEnumerable)raw) { Dictionary<string, object> r = (Dictionary<string, object>)record; string serial = Value(r, "serialNumber"); if (!string.IsNullOrWhiteSpace(serial)) results[serial.Trim().ToUpperInvariant()] = Value(r, "groupTag"); }
                url = Value(page, "@odata.nextLink");
            }
            return results;
        }
        private static string Token(EntraSettings s, X509Certificate2 c)
        {
            string endpoint = "https://login.microsoftonline.com/" + s.TenantId + "/oauth2/v2.0/token"; string assertion = Assertion(s.ClientId, endpoint, c); string form = "client_id=" + HttpUtility.UrlEncode(s.ClientId) + "&scope=" + HttpUtility.UrlEncode("https://graph.microsoft.com/.default") + "&grant_type=client_credentials&client_assertion_type=" + HttpUtility.UrlEncode("urn:ietf:params:oauth:client-assertion-type:jwt-bearer") + "&client_assertion=" + HttpUtility.UrlEncode(assertion);
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(endpoint); request.Method = "POST"; request.ContentType = "application/x-www-form-urlencoded"; byte[] bytes = Encoding.UTF8.GetBytes(form); request.ContentLength = bytes.Length; using (Stream output = request.GetRequestStream()) output.Write(bytes, 0, bytes.Length);
            JavaScriptSerializer json = new JavaScriptSerializer(); return Value(GetJson(request, json), "access_token");
        }
        private static string Assertion(string clientId, string audience, X509Certificate2 certificate)
        {
            string header = B64("{\"alg\":\"RS256\",\"typ\":\"JWT\",\"x5t\":\"" + B64(certificate.GetCertHash()) + "\"}"); long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(); string payload = B64("{\"aud\":\"" + audience + "\",\"iss\":\"" + clientId + "\",\"sub\":\"" + clientId + "\",\"jti\":\"" + Guid.NewGuid().ToString() + "\",\"nbf\":" + now + ",\"exp\":" + (now + 300) + "}"); byte[] data = Encoding.ASCII.GetBytes(header + "." + payload); using (RSA rsa = certificate.GetRSAPrivateKey()) return Encoding.ASCII.GetString(data) + "." + B64(rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
        private static Dictionary<string, object> GetJson(HttpWebRequest request, JavaScriptSerializer json)
        {
            try
            {
                using (WebResponse response = request.GetResponse()) using (StreamReader reader = new StreamReader(response.GetResponseStream())) return json.Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
            }
            catch (WebException ex)
            {
                string details = ex.Message;
                if (ex.Response != null)
                {
                    using (StreamReader reader = new StreamReader(ex.Response.GetResponseStream())) details = reader.ReadToEnd();
                }
                throw new InvalidOperationException("Microsoft Graph request failed for " + request.Method + " " + request.RequestUri.AbsolutePath + ": " + details, ex);
            }
        }
        private static string Value(Dictionary<string, object> dictionary, string key) { object value; return dictionary != null && dictionary.TryGetValue(key, out value) && value != null ? Convert.ToString(value) : null; }
        private static string B64(string s) { return B64(Encoding.UTF8.GetBytes(s)); } private static string B64(byte[] bytes) { return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
    }
}
