服务端模组（DLL 插件）放在这里。

怎么装
  把模组 dll 连同它的私有依赖一起放进本目录即可，子目录也行：
  宿主会递归扫描本目录下所有 *.dll，并实例化其中每个实现 OpenLethe.Plugins.IPlugin 的类型。
  没有清单文件也能加载；host 契约（OpenLethe.PluginHost.dll）不要复制进来。

生效的目录
  用 PortableLethe 框架启动：就是本目录（框架升级会原样保留，不会清掉模组）
  直接手动启动服务端：也是本目录（插件根默认相对内容根）
  想换位置：环境变量 Plugins__Dir=<绝对路径>，或 appsettings.json 的 Plugins:Dir

停用
  某个子目录里放一个 plugin.json 写 {"enabled": false} → 该目录整体停用；
  或者把 dll 改名成 *.dll.disabled（不匹配 *.dll，天然跳过）。

日志
  logs\plugins\<dll 文件名>.log   —— 加载失败、无 IPlugin、ConfigureServices 抛异常都写这里
  服务端控制台/日志里每次启动有一行： [plugin] N plugin(s) loaded from '<目录>' (M dll(s) scanned)
