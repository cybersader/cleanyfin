# Keep AccessibilityService and MainActivity intact if minification is ever enabled.
-keep class com.cleanyfin.tvcompanion.MainActivity { *; }
-keep class com.cleanyfin.tvcompanion.QuickMarkAccessibilityService { *; }
