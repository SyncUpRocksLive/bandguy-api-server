<#import "template.ftl" as layout>
<@layout.registrationLayout displayMessage=false; section>
    <#if section = "title">
        ${msg("infoTitle")}
    <#elseif section = "header">
        ${msg("infoTitle")}
    <#elseif section = "form">
        <div class="syncup-form-title">
            <h2>${messageHeader!msg("infoTitle")}</h2>
            <p>${kcSanitize(message.summary)?no_esc}</p>
        </div>
        <#if actionUri?has_content>
            <a class="syncup-primary" href="${actionUri}">${msg("proceedWithAction")}</a>
        <#elseif pageRedirectUri?has_content>
            <a class="syncup-primary" href="${pageRedirectUri}">${msg("backToApplication")}</a>
        </#if>
    </#if>
</@>
