package ru.bloodrusher.auth;

import org.bukkit.Bukkit;
import org.bukkit.ChatColor;
import org.bukkit.NamespacedKey;
import org.bukkit.entity.Player;
import org.bukkit.persistence.PersistentDataType;
import org.bukkit.event.EventHandler;
import org.bukkit.event.Listener;
import org.bukkit.event.block.BlockBreakEvent;
import org.bukkit.event.block.BlockPlaceEvent;
import org.bukkit.event.entity.EntityDamageEvent;
import org.bukkit.event.entity.EntityPickupItemEvent;
import org.bukkit.event.entity.FoodLevelChangeEvent;
import org.bukkit.event.inventory.InventoryClickEvent;
import org.bukkit.event.inventory.InventoryDragEvent;
import org.bukkit.event.player.AsyncPlayerChatEvent;
import org.bukkit.event.player.PlayerCommandPreprocessEvent;
import org.bukkit.event.player.PlayerDropItemEvent;
import org.bukkit.event.player.PlayerInteractEntityEvent;
import org.bukkit.event.player.PlayerInteractEvent;
import org.bukkit.event.player.PlayerJoinEvent;
import org.bukkit.event.player.PlayerMoveEvent;
import org.bukkit.event.player.PlayerQuitEvent;
import org.bukkit.event.player.PlayerSwapHandItemsEvent;
import org.bukkit.plugin.messaging.PluginMessageListener;
import org.bukkit.plugin.java.JavaPlugin;

import java.net.URI;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.nio.charset.StandardCharsets;
import java.time.Duration;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.ConcurrentHashMap;
import java.util.regex.Pattern;

public final class BloodrusherAuthPlugin extends JavaPlugin implements Listener, PluginMessageListener {
    private static final String CHANNEL = "bloodrusher:auth";
    private static final Pattern TOKEN_PATTERN = Pattern.compile("^BR1:([A-Za-z0-9_-]{40,100})$");
    private static final Pattern NICK_PATTERN = Pattern.compile("^[A-Za-z0-9_]{3,16}$");
    private static final Pattern PROFILE_ID_PATTERN = Pattern.compile("\\\"profileId\\\"\\s*:\\s*\\\"([0-9a-fA-F-]{36})\\\"");

    private final Map<UUID, PlayerState> pending = new ConcurrentHashMap<>();
    private HttpClient http;
    private String apiUrl;
    private String serverKey;

    @Override
    public void onEnable() {
        saveDefaultConfig();
        apiUrl = getConfig().getString("api-base-url", "http://5.231.75.24:25998").replaceAll("/+$", "");
        serverKey = getConfig().getString("server-key", "");
        http = HttpClient.newBuilder().connectTimeout(Duration.ofSeconds(3)).build();

        getServer().getPluginManager().registerEvents(this, this);
        getServer().getMessenger().registerIncomingPluginChannel(this, CHANNEL, this);
        getServer().getMessenger().registerOutgoingPluginChannel(this, CHANNEL);

        getLogger().info("BloodrusherAuth 0.2.0 enabled.");
        if (serverKey.length() < 32 || serverKey.startsWith("REPLACE_"))
            getLogger().severe("API server-key is not configured. Authentication will fail closed.");
    }

    @Override
    public void onDisable() {
        for (Player player : Bukkit.getOnlinePlayers()) {
            PlayerState state = pending.remove(player.getUniqueId());
            if (state != null) restore(player, state);
        }
        getServer().getMessenger().unregisterIncomingPluginChannel(this, CHANNEL, this);
        getServer().getMessenger().unregisterOutgoingPluginChannel(this, CHANNEL);
    }

    @EventHandler
    public void onJoin(PlayerJoinEvent event) {
        Player player = event.getPlayer();
        event.setJoinMessage(null);

        PlayerState state = new PlayerState(player.getWalkSpeed(), player.getFlySpeed(),
                player.getAllowFlight(), player.isFlying(), player.isInvulnerable(), player.isCollidable());
        pending.put(player.getUniqueId(), state);

        player.setWalkSpeed(0.0f);
        player.setFlySpeed(0.0f);
        player.setInvulnerable(true);
        player.setCollidable(false);

        for (Player other : Bukkit.getOnlinePlayers()) {
            if (other.equals(player)) continue;
            other.hidePlayer(this, player);
            player.hidePlayer(this, other);
        }

        player.sendMessage(ChatColor.YELLOW + "[Bloodrusher] Проверяем пропуск лаунчера...");
        int seconds = Math.max(5, getConfig().getInt("auth-timeout-seconds", 15));
        Bukkit.getScheduler().runTaskLater(this, () -> {
            PlayerState stillPending = pending.remove(player.getUniqueId());
            if (stillPending != null && player.isOnline()) {
                player.kickPlayer(ChatColor.RED + "Вход доступен только через Bloodrusher Launcher.");
            }
        }, seconds * 20L);
    }

    @Override
    public void onPluginMessageReceived(String channel, Player player, byte[] message) {
        if (!CHANNEL.equals(channel) || player == null || !pending.containsKey(player.getUniqueId()))
            return;

        if (message == null || message.length > 256) {
            deny(player, "Некорректный пакет авторизации.");
            return;
        }

        String payload = new String(message, StandardCharsets.UTF_8);
        var matcher = TOKEN_PATTERN.matcher(payload);
        if (!matcher.matches() || !NICK_PATTERN.matcher(player.getName()).matches()) {
            deny(player, "Некорректный пропуск Bloodrusher.");
            return;
        }

        String ticket = matcher.group(1);
        Bukkit.getScheduler().runTaskAsynchronously(this, () -> verifyWithApi(player, ticket));
    }

    private void verifyWithApi(Player player, String ticket) {
        boolean valid = false;
        String profileId = null;
        String error = "Сервер авторизации временно недоступен.";
        try {
            if (serverKey.length() < 32 || serverKey.startsWith("REPLACE_"))
                throw new IllegalStateException("Server key is not configured");

            String body = "{\"ticket\":\"" + ticket + "\",\"nickname\":\"" + player.getName() + "\"}";
            HttpRequest request = HttpRequest.newBuilder()
                    .uri(URI.create(apiUrl + "/internal/v1/tickets/consume"))
                    .timeout(Duration.ofSeconds(5))
                    .header("Content-Type", "application/json")
                    .header("X-Bloodrusher-Server-Key", serverKey)
                    .POST(HttpRequest.BodyPublishers.ofString(body))
                    .build();
            HttpResponse<String> response = http.send(request, HttpResponse.BodyHandlers.ofString());
            valid = response.statusCode() == 200 && response.body().contains("\"valid\":true");
            if (valid) {
                var idMatcher = PROFILE_ID_PATTERN.matcher(response.body());
                if (idMatcher.find()) profileId = idMatcher.group(1);
                else valid = false;
            }
            if (!valid) error = "Пропуск истёк, уже использован или не принадлежит этому нику.";
        } catch (Exception ex) {
            getLogger().warning("Ticket verification failed: " + ex.getMessage());
        }

        final boolean accepted = valid;
        final String acceptedProfileId = profileId;
        final String failureMessage = error;
        Bukkit.getScheduler().runTask(this, () -> {
            if (!player.isOnline() || !pending.containsKey(player.getUniqueId())) return;
            if (!accepted) {
                deny(player, failureMessage);
                return;
            }

            PlayerState state = pending.remove(player.getUniqueId());
            if (state != null) restore(player, state);
            player.getPersistentDataContainer().set(
                    new NamespacedKey(this, "profile_id"),
                    PersistentDataType.STRING,
                    acceptedProfileId);
            for (Player other : Bukkit.getOnlinePlayers()) {
                if (other.equals(player)) continue;
                other.showPlayer(this, player);
                player.showPlayer(this, other);
            }
            player.sendMessage(ChatColor.GREEN + "[Bloodrusher] Аккаунт подтверждён. Добро пожаловать!");
            Bukkit.broadcastMessage(ChatColor.GREEN + "[Bloodrusher] " + ChatColor.WHITE
                    + player.getName() + ChatColor.GRAY + " вошёл на сервер.");
            getLogger().info("Authenticated profile nickname " + player.getName());
        });
    }

    private void deny(Player player, String message) {
        Bukkit.getScheduler().runTask(this, () -> {
            if (player.isOnline()) player.kickPlayer(ChatColor.RED + message);
        });
    }

    private boolean isPending(Player player) {
        return pending.containsKey(player.getUniqueId());
    }

    private void restore(Player player, PlayerState state) {
        player.setWalkSpeed(state.walkSpeed);
        player.setFlySpeed(state.flySpeed);
        player.setInvulnerable(state.invulnerable);
        player.setCollidable(state.collidable);
        player.setAllowFlight(state.allowFlight);
        if (state.allowFlight) player.setFlying(state.flying);
    }

    @EventHandler public void onMove(PlayerMoveEvent e) { if (isPending(e.getPlayer())) e.setCancelled(true); }
    @EventHandler public void onInteract(PlayerInteractEvent e) { if (isPending(e.getPlayer())) e.setCancelled(true); }
    @EventHandler public void onInteractEntity(PlayerInteractEntityEvent e) { if (isPending(e.getPlayer())) e.setCancelled(true); }
    @EventHandler public void onBreak(BlockBreakEvent e) { if (isPending(e.getPlayer())) e.setCancelled(true); }
    @EventHandler public void onPlace(BlockPlaceEvent e) { if (isPending(e.getPlayer())) e.setCancelled(true); }
    @EventHandler public void onDrop(PlayerDropItemEvent e) { if (isPending(e.getPlayer())) e.setCancelled(true); }
    @EventHandler public void onPickup(EntityPickupItemEvent e) { if (e.getEntity() instanceof Player p && isPending(p)) e.setCancelled(true); }
    @EventHandler public void onInventoryClick(InventoryClickEvent e) { if (e.getWhoClicked() instanceof Player p && isPending(p)) e.setCancelled(true); }
    @EventHandler public void onInventoryDrag(InventoryDragEvent e) { if (e.getWhoClicked() instanceof Player p && isPending(p)) e.setCancelled(true); }
    @EventHandler public void onSwap(PlayerSwapHandItemsEvent e) { if (isPending(e.getPlayer())) e.setCancelled(true); }
    @EventHandler public void onCommand(PlayerCommandPreprocessEvent e) { if (isPending(e.getPlayer())) e.setCancelled(true); }
    @SuppressWarnings("deprecation") @EventHandler public void onChat(AsyncPlayerChatEvent e) { if (isPending(e.getPlayer())) e.setCancelled(true); }
    @EventHandler public void onDamage(EntityDamageEvent e) { if (e.getEntity() instanceof Player p && isPending(p)) e.setCancelled(true); }
    @EventHandler public void onFood(FoodLevelChangeEvent e) { if (e.getEntity() instanceof Player p && isPending(p)) e.setCancelled(true); }

    @EventHandler
    public void onQuit(PlayerQuitEvent event) {
        PlayerState state = pending.remove(event.getPlayer().getUniqueId());
        if (state != null) restore(event.getPlayer(), state);
        event.setQuitMessage(null);
    }

    private record PlayerState(float walkSpeed, float flySpeed, boolean allowFlight,
                               boolean flying, boolean invulnerable, boolean collidable) { }
}