技术架构：.net10/osu!framework  
介绍：一个酷狗概念版音乐播放器

参考项目：https://github.com/MakcRe/KuGouMusicApi  # 音乐API
https://github.com/ppy/osu-framework  # UI框架  本地源码"D:\temp\osu-framework-master"
https://github.com/ppy/osu  # 游戏引擎 本地源码"D:\temp\osu"
https://github.com/hoowhoami/EchoMusic  # 音乐播放器引擎
详细阅读各项目的readme.md  

继承KuGouMusicAPI的部分
- 登录
WARNING!!此过程可能会产生版权数据，请务必在24小时内删除它们

继承osu!的部分：
- UI
- 主界面圆饼
- 两侧闪光
- 星星喷泉

C:\Users\Administrator\RiderProjects\osu_player\ui设计稿.png
为避免产生过多token消费，无需验证，专注实现
总是使用 Release 配置构建（dotnet build -c Release），不要用 Debug
构建完帮我启动（运行 Release 输出）
已知默认情况下命令执行结束后其开启的进程也会跟着结束
每次改代码前先读项目根目录的「大肥鱼的小本本.md」，里面是已踩过的坑，别重复踩