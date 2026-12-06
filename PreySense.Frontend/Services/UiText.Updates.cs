namespace PreySense.Frontend.Services;

internal static partial class UiText
{
    private static void AddUpdateText()
    {
        (string Key, string Chinese, string Hindi, string Spanish, string French, string Turkish)[] rows =
        [
            ("Updates", "更新", "अपडेट", "Actualizaciones", "Mises à jour", "Güncellemeler"),
            ("Check for Updates", "检查更新", "अपडेट जाँचें", "Buscar actualizaciones", "Rechercher des mises à jour", "Güncellemeleri Denetle"),
            ("Check for Updates at Startup", "启动时检查更新", "शुरू होने पर अपडेट जाँचें", "Buscar actualizaciones al iniciar", "Rechercher les mises à jour au démarrage", "Başlangıçta Güncellemeleri Denetle"),
            ("Check", "检查", "जाँचें", "Buscar", "Rechercher", "Denetle"),
            ("Notifications", "通知", "सूचनाएँ", "Notificaciones", "Notifications", "Bildirimler"),
            ("On", "开启", "चालू", "Activado", "Activé", "Açık"),
            ("Hide When Another Window Is Focused", "切换到其他窗口时隐藏", "दूसरी विंडो पर जाने पर छिपाएँ", "Ocultar al cambiar a otra ventana", "Masquer quand une autre fenêtre est active", "Başka Pencereye Geçince Gizle"),
            ("Limited By", "限制因素", "सीमित करने वाला", "Limitado por", "Limité par", "Sınırlayan"),
            ("Limits unavailable", "限制不可用", "सीमाएँ उपलब्ध नहीं", "Límites no disponibles", "Limites indisponibles", "Sınırlar kullanılamıyor"),
            ("Limit {0}", "限制 {0}", "सीमा {0}", "Límite {0}", "Limite {0}", "Sınır {0}"),
            ("Limit unavailable", "限制不可用", "सीमा उपलब्ध नहीं", "Límite no disponible", "Limite indisponible", "Sınır kullanılamıyor"),
            ("GPU asleep", "GPU 休眠中", "GPU सो रहा है", "GPU en reposo", "GPU en veille", "GPU uykuda"),
            ("Power limit", "功率限制", "पावर सीमा", "Límite de potencia", "Limite de puissance", "Güç sınırı"),
            ("Critical temperature", "临界温度", "गंभीर तापमान", "Temperatura crítica", "Température critique", "Kritik sıcaklık"),
            ("Nothing", "无", "कुछ नहीं", "Nada", "Rien", "Hiçbir şey"),
            ("Power brake", "功率制动", "पावर ब्रेक", "Freno de potencia", "Frein de puissance", "Güç freni"),
            ("Hardware slowdown", "硬件降速", "हार्डवेयर धीमा", "Ralentización de hardware", "Ralentissement matériel", "Donanım yavaşlatması"),
            ("Idle", "空闲", "निष्क्रिय", "Inactiva", "Inactif", "Boşta"),
            ("Power…", "功率…", "पावर…", "Potencia…", "Puissance…", "Güç…"),
            ("Battery Health", "电池健康", "बैटरी स्वास्थ्य", "Salud de la batería", "Santé de la batterie", "Pil Sağlığı"),
            ("Now", "当前", "अभी", "Ahora", "Maintenant", "Şimdi"),
            ("State", "状态", "स्थिति", "Estado", "État", "Durum"),
            ("Charge", "电量", "चार्ज", "Carga", "Charge", "Şarj"),
            ("Power", "功率", "पावर", "Potencia", "Puissance", "Güç"),
            ("Voltage", "电压", "वोल्टेज", "Voltaje", "Tension", "Gerilim"),
            ("Time Remaining", "剩余时间", "शेष समय", "Tiempo restante", "Temps restant", "Kalan Süre"),
            ("Details", "详细信息", "विवरण", "Detalles", "Détails", "Ayrıntılar"),
            ("Design Capacity", "设计容量", "डिज़ाइन क्षमता", "Capacidad de diseño", "Capacité nominale", "Tasarım Kapasitesi"),
            ("Full Charge Capacity", "满充容量", "पूर्ण चार्ज क्षमता", "Capacidad a plena carga", "Capacité de charge complète", "Tam Şarj Kapasitesi"),
            ("Wear", "损耗", "घिसाव", "Desgaste", "Usure", "Yıpranma"),
            ("Charge Cycles", "充电循环", "चार्ज चक्र", "Ciclos de carga", "Cycles de charge", "Şarj Döngüsü"),
            ("Temperature", "温度", "तापमान", "Temperatura", "Température", "Sıcaklık"),
            ("Model", "型号", "मॉडल", "Modelo", "Modèle", "Model"),
            ("No battery found", "未找到电池", "कोई बैटरी नहीं मिली", "No se encontró batería", "Aucune batterie trouvée", "Pil bulunamadı"),
            ("{0} of {1} Wh", "{0} / {1} Wh", "{1} में से {0} Wh", "{0} de {1} Wh", "{0} sur {1} Wh", "{0} / {1} Wh"),
            ("{0} cycles", "{0} 次循环", "{0} चक्र", "{0} ciclos", "{0} cycles", "{0} döngü"),
            ("Held at the charge limit", "保持在充电上限", "चार्ज सीमा पर रोका गया", "Mantenida en el límite de carga", "Maintenue à la limite de charge", "Şarj sınırında tutuluyor"),
            ("Plugged in, not charging", "已接通电源，未充电", "प्लग इन, चार्ज नहीं हो रहा", "Enchufado, sin cargar", "Branché, pas en charge", "Prize takılı, şarj olmuyor"),
            ("Battery…", "电池…", "बैटरी…", "Batería…", "Batterie…", "Pil…"),
            ("Windows Power Mode", "Windows 电源模式", "Windows पावर मोड", "Modo de energía de Windows", "Mode d'alimentation Windows", "Windows Güç Modu"),
            ("Best power efficiency", "最佳能效", "सर्वोत्तम ऊर्जा दक्षता", "Mejor eficiencia energética", "Meilleure efficacité énergétique", "En İyi Güç Verimliliği"),
            ("Best performance", "最佳性能", "सर्वोत्तम प्रदर्शन", "Mejor rendimiento", "Meilleures performances", "En İyi Performans"),
            ("Don't change", "不更改", "न बदलें", "No cambiar", "Ne pas modifier", "Değiştirme"),
            ("On-Screen Display", "屏幕显示", "ऑन-स्क्रीन डिस्प्ले", "Aviso en pantalla", "Affichage à l'écran", "Ekran Göstergesi"),
            ("CPU Temperature Icon", "CPU 温度图标", "CPU तापमान आइकन", "Icono de temperatura de CPU", "Icône de température CPU", "CPU Sıcaklık Simgesi"),
            ("GPU Temperature Icon", "GPU 温度图标", "GPU तापमान आइकन", "Icono de temperatura de GPU", "Icône de température GPU", "GPU Sıcaklık Simgesi"),
            ("Update now", "立即更新", "अभी अपडेट करें", "Actualizar ahora", "Mettre à jour", "Şimdi Güncelle"),
            ("Not now", "以后再说", "अभी नहीं", "Ahora no", "Plus tard", "Şimdi Değil"),
            ("Skip this version", "跳过此版本", "यह संस्करण छोड़ें", "Omitir esta versión", "Ignorer cette version", "Bu Sürümü Atla"),
            ("PreySense {0} is the latest version.", "PreySense {0} 已是最新版本。", "PreySense {0} नवीनतम संस्करण है।", "PreySense {0} es la última versión.", "PreySense {0} est la dernière version.", "PreySense {0} en son sürüm."),
            ("Could not check for updates.", "无法检查更新。", "अपडेट जाँच नहीं हो सकी।", "No se pudo buscar actualizaciones.", "Impossible de rechercher les mises à jour.", "Güncellemeler denetlenemedi."),
            ("PreySense will download the update, restart and keep your settings.", "PreySense 将下载更新并重新启动，您的设置会保留。", "PreySense अपडेट डाउनलोड करके फिर से शुरू होगा और आपकी सेटिंग्स बनी रहेंगी।", "PreySense descargará la actualización y se reiniciará conservando tu configuración.", "PreySense téléchargera la mise à jour et redémarrera en conservant vos réglages.", "PreySense güncellemeyi indirip yeniden başlayacak, ayarlarınız korunacak."),
            ("Refresh Rate", "刷新率", "रिफ्रेश रेट", "Tasa de refresco", "Taux de rafraîchissement", "Yenileme Hızı"),
            ("MUX (restart)", "MUX（需重启）", "MUX (रीस्टार्ट)", "MUX (reinicia)", "MUX (redémarrage)", "MUX (yeniden başlatır)"),
            ("The new version could not start, so PreySense kept the current one. Windows may have blocked it (Smart App Control or another app control policy).",
                "新版本无法启动，PreySense 已保留当前版本。Windows 可能阻止了它（智能应用控制或其他应用控制策略）。",
                "नया संस्करण शुरू नहीं हो सका, इसलिए PreySense ने मौजूदा संस्करण रखा। हो सकता है Windows ने इसे रोका हो (स्मार्ट ऐप कंट्रोल या कोई अन्य ऐप नियंत्रण नीति)।",
                "La nueva versión no pudo iniciarse, así que PreySense conservó la actual. Puede que Windows la haya bloqueado (Control inteligente de aplicaciones u otra directiva de control de aplicaciones).",
                "La nouvelle version n’a pas pu démarrer : PreySense a conservé la version actuelle. Windows l’a peut-être bloquée (Smart App Control ou une autre stratégie de contrôle des applications).",
                "Yeni sürüm başlatılamadı, bu yüzden PreySense mevcut sürümü korudu. Windows engellemiş olabilir (Akıllı Uygulama Denetimi veya başka bir uygulama denetimi ilkesi)."),
            ("The update could not be installed.", "无法安装更新。", "अपडेट इंस्टॉल नहीं हो सका।", "No se pudo instalar la actualización.", "Impossible d’installer la mise à jour.", "Güncelleme yüklenemedi."),
        ];
        foreach (var row in rows)
        {
            Chinese[row.Key] = row.Chinese;
            Hindi[row.Key] = row.Hindi;
            Spanish[row.Key] = row.Spanish;
            French[row.Key] = row.French;
            Turkish[row.Key] = row.Turkish;
        }
    }
}
