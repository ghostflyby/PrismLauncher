# JSON 类型化：原则与生成器事实

> 本文档记录 JSON 类型化（JsonObject/JsonNode 手工读写 → 类型化探针 + 源生成序列化）的**约束性原则**与源生成器事实。原则由项目所有者裁定，不允许以"测试有没有断言"为由遗忘或倒退。

## 1. 约束性原则

**判据只有一个：断言的结果的消费者是否存在。**

- 面向 **外部行为**（跨启动器文件、第三方协议、外部程序要读的形状）→ 该行为保留。
- 面向 **内部使用** → 迁移到更加合理的失败行为，并用 **自定义 Converter 保持输入兼容**。
- "**错误面固定**"（错误文案、逐字段降级、字节形状是我们自己写自己读） **不构成保留理由**——那是内部失败路径。
- **读兼容，不保证写兼容**：读必须解析外部/历史文件（含上游写出的全部真实形状，用 Converter 保持）；写形状自由，我们写什么就是什么。
- **凡是有固定结构化格式且我们要消费的，都使用数据类型和序列化**。游戏和加载器本身不容忍奇怪格式——"启发式读取"不是豁免。
- **不透明子区域建模成字典**（动态键 → `Dictionary<string, T>`；真正的多态片段 → `JsonElement` + mapper）。
- 测试有没有断言 **不是判据**。钉住内部行为的断言随迁移更新为新契约。
- **launcher 作为存储持久化的内容一律是类型化 JSON**：走源生成的类型信息；[reform/LAYERING.md](reform/LAYERING.md) §6 的存储文件另有一个属于存储类型自己的序列化上下文——`StoreJsonContext`（`FlintLauncher.Core/StoreJsonContext.cs`）——缩进写出，不带注释。下载账本保持紧凑、字节兼容的形态。

## 2. 源生成器事实（已验证，勿再踩）

1. 嵌套 `JsonSerializerContext` 无生成元数据（CS0534）——context 必须命名空间层级、一文件一声明。
2. `[JsonExtensionData]` 属性不能 init-only（报误导性的 ctor 绑定错误）。
3. **init 属性 + 命名策略/参数化 creator 的真正坑是命名碰撞**：getter-only 计算属性按策略取名，与显式 wire 名相撞时 Configure 抛 InvalidOperationException。计算视图一律 `[JsonIgnore]`； **与 init-only 无关**（init 全保留）。
4. **集合/字典的元素** null 不被 `RespectNullableAnnotations` 覆盖（绑定层在任何选项下都放行元素 null，已实验确认）。处理只有两种， **没有第三种**：要么给成员挂"丢弃 null 元素"的 Converter 并 **标注非空**（标签由 wire 层成立，消费者零判空，如 `ModrinthVersionFileListConverter`）；要么 **标注可空**保留 null 由消费者处理。禁止在 mapper/消费者里散布 `?? throw`/`is null` 守卫来冒充标签。
5. `JsonConverter` 类定义不生效——必须 `[JsonConverter]` 挂到属性； **ctor 参数绑定路径用类型级 converter（Dictionary 子类）最稳**。

## 3. 垃圾/手改输入的读取行为

以下形状只在垃圾或手改文件里出现，真实上游文件不受影响。

- fabric/quilt `name` 出现但类型错误 → 取 mod id，符合 spec 默认。
- litemod `version` 存在但类型错误 → 回落 `revision`。
- mcmod `requiredMods` 存在但类型错误/JSON null → 回落 `dependencies`。
- Flame 指纹/文件响应中 `data`/`exactMatches`/`file` 类型错误、`fileFingerprint` 垃圾 → 整个响应 EmitFailed；Projects 步骤语法垃圾静默返回。
- `"requires": null`（字面 null 成员）在 OneSix 版本格式读为空集。
- formatVersion 显式 JSON null 与缺失同判（JsonElement? 可空绑定；缺失时非必需门回落 InitialRelease，必需门仍失败）——探针与直接元素两条路径行为一致。
- Flame 版本列表端点的语法/形状错误统一为 invalid-response 502。

## 4. 保留为动态形状的部分

- settings 的动态形状：设置值里承载任意 JSON 文本的助手（`Settings/SettingsJson.cs` 的 `ToMap`/`ToStringList`）。
- auth 协议响应的探测助手：`AccountData.GetString(JsonNode)` 家族，服务 MSA/XSTS 步骤，与 accounts.json 的读写无关。
