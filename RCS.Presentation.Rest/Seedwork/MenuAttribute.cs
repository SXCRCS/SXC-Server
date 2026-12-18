using System;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 指示 Action 需要当前用户拥有其中任一菜单的访问权（由 MenuFilter 统一校验）
    /// </summary>
    /// <param name="urls">菜单地址，与 T_SYS_MENU.MENU_PARAM 一致</param>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class MenuAttribute(params string[] urls) : Attribute
    {
        /// <summary>
        /// 菜单地址（任一有权即放行）
        /// </summary>
        public string[] Urls { get; } = urls;
    }
}
