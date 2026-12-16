using System;

namespace FactoryGenerator.Attributes;

/// <summary>
/// Makes the <see cref="BooleanAttribute"/> key <paramref name="key"/> a feature switch. Instead of being passed
/// in at runtime, its value is read from the <see cref="AppContext"/> switch of the same name, which trimmed and
/// AOT-compiled applications can fix at build time
/// (<c>&lt;RuntimeHostConfigurationOption Include="key" Value="false" Trim="true" /&gt;</c>), removing every
/// implementation the switch disables.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class FeatureSwitchAttribute(string key) : Attribute
{
    public string Key { get; } = key;
}
