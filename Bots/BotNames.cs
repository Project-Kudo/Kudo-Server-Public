// Names for the bots: 30% "Fall Guy 1234", 40% something a real player would pick, 30% the game's own
// three-word names from 2020 ("Wobbly Green Bean"). Big word lists (thousands of three-word names, tens of thousands of
// player-style ones) and a memory of the last names used, shared by all server slots (BotNamesRecent.txt next to the
// slots), so the same names don't keep coming back show after show. One name per bot slot for the whole show (the
// outfit is kept by name too), never the same name twice in a show.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MelonLoader;

namespace KudoServer
{
    public static class BotNames
    {
        private static readonly Random _rng = new Random();
        private static readonly Dictionary<int, string> _bySlot = new Dictionary<int, string>();
        private static readonly HashSet<string> _used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<string> _recent = new List<string>();
        private static readonly HashSet<string> _recentSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private const int RecentKeep = 3000;
        private static bool _loaded;
        private const string Pickle = "Dummy Pickle";
        private static int _pickleSlot = -1;

        public static string For(int slot)
        {
            lock (_bySlot)
            {
                if (_bySlot.TryGetValue(slot, out var n)) return n;
                // there's always one Dummy Pickle in a show, on a random bot
                if (_pickleSlot < 0) _pickleSlot = _rng.Next(Math.Max(1, Math.Min(LoggingProcessor.DummyCount, LoggingProcessor.LobbySize - 8)));   // (the last slots can be cut when real players fill the lobby)
                if (slot == _pickleSlot) { _used.Add(Pickle); _bySlot[slot] = Pickle; return Pickle; }
                LoadRecent();
                for (int tries = 0; tries < 200; tries++)
                {
                    double r = _rng.NextDouble();
                    n = r < 0.3 ? $"Fall Guy {_rng.Next(1000, 10000)}" : r < 0.7 ? Human() : ThreeWords();
                    if (n.Length > 24 || _used.Contains(n) || n == Pickle) continue;
                    if (tries < 150 && _recentSet.Contains(n)) continue;      // seen lately: another one
                    break;
                }
                _used.Add(n);
                _bySlot[slot] = n;
                Remember(n);
                return n;
            }
        }

        // ---- shared memory of the last few thousand names ----
        private static string RecentFile
        {
            get
            {
                try
                {
                    var root = new DirectoryInfo(MelonLoader.Utils.MelonEnvironment.GameRootDirectory);
                    if (root.Name.StartsWith("slot-") && root.Parent != null) return Path.Combine(root.Parent.FullName, "BotNamesRecent.txt");
                }
                catch { }
                return Path.Combine(MelonLoader.Utils.MelonEnvironment.UserDataDirectory, "BotNamesRecent.txt");
            }
        }
        private static void LoadRecent()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(RecentFile)) return;
                foreach (var l in File.ReadAllLines(RecentFile)) { var s = l.Trim(); if (s.Length > 0 && _recentSet.Add(s)) _recent.Add(s); }
            }
            catch (Exception e) { MelonLogger.Warning("[bots] reading recent bot names: " + e.Message); }
        }
        private static void Remember(string n)
        {
            if (_recentSet.Add(n)) _recent.Add(n);
            while (_recent.Count > RecentKeep) { _recentSet.Remove(_recent[0]); _recent.RemoveAt(0); }
            try { File.WriteAllLines(RecentFile, _recent); } catch { }   // (another slot writing it at the same moment: next time)
        }

        // ---- the game's own: [adjective] [adjective] [noun] ----
        private static string ThreeWords()
        {
            string a = Pick(A1), b = Pick(A2);
            while (b == a) b = Pick(A2);
            return $"{a} {b} {Pick(N)}";
        }

        // ---- what a person might call themselves ----
        private static string Human()
        {
            if (_rng.NextDouble() < 0.25) return Pick(Handmade);                  // hand-written ones
            string f = Pick(First), w = Pick(Word), w2 = Pick(Word2), wB = Pick(Word);
            int y = _rng.Next(1995, 2014), num = _rng.Next(1, 100), big = _rng.Next(100, 10000);
            switch (_rng.Next(24))
            {
                case 0: return $"{f}{num}";                                      // jake27
                case 1: return $"{Cap(f)}{y}";                                    // Emma2009
                case 2: return $"{Cap(w)}{Cap(w2)}{num}";                         // ShadowSlayer42
                case 3: return $"xX{Cap(w)}{Cap(w2)}Xx";                          // xXPixelGodXx
                case 4: return $"{w}_{w2}";                                       // salty_gamer
                case 5: return $"TTV_{Cap(f)}{Cap(w)}";                           // TTV_LeoNova
                case 6: return $"its{f}{_rng.Next(0, 10)}";                       // itsmaya3
                case 7: return $"{Cap(w)}{Cap(f)}";                               // CookieMilo
                case 8: return $"{f}.{w}";                                        // tom.waffle
                case 9: return Leet(Cap(w) + Cap(w2));                            // N1nj4G0d
                case 10: return $"{Cap(f)}_{Cap(w)}_{num}";                       // Lena_Frost_7
                case 11: return $"not{Cap(w)}";                                   // notGoblin
                case 12: return $"{w}{w2}{y % 100:00}";                           // tigerhunter09
                case 13: return $"{Cap(f)}{Cap(w)}YT";                            // HugoBlazeYT
                case 14: return $"{w}{wB}";                                       // mangoviper
                case 15: return $"{Cap(w)}{Cap(wB)}{big}";                        // FrostTaco4821
                case 16: return $"{f}_{f.Length}{num}";                           // leo_342
                case 17: return $"the{Cap(w)}{Cap(w2)}";                          // theBeanKing
                case 18: return $"{Cap(f)}The{Cap(w)}";                           // MiloTheOtter
                case 19: return $"{w.ToUpperInvariant()}_{num}";                  // NOVA_12
                case 20: return $"{f}{Cap(w)}{Cap(w2)}";                          // lenaPixelMain
                case 21: return $"{Cap(w)}Is{Cap(wB)}";                           // TacoIsLife -ish
                case 22: return $"x{f}{y % 100:00}x";                             // xjake07x
                default: return $"{Cap(f)}{(char)('A' + _rng.Next(26))}{num}";    // DanielK19
            }
        }

        private static string Pick(string[] a) => a[_rng.Next(a.Length)];
        private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);
        private static string Leet(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
                sb.Append(_rng.NextDouble() < 0.5 ? (char.ToLowerInvariant(c) switch { 'o' => '0', 'i' => '1', 'e' => '3', 'a' => '4', 's' => '5', _ => c }) : c);
            return sb.ToString();
        }

        private static readonly string[] A1 =
        {
            "Wobbly", "Graceful", "Amazing", "Electric", "Unlucky", "Wise", "Powerful", "Fabulous", "Always",
            "Secret", "Fancy", "Bouncy", "Sneaky", "Clumsy", "Mighty", "Jolly", "Fearless", "Speedy", "Lucky",
            "Grumpy", "Happy", "Silly", "Brave", "Dizzy", "Fluffy", "Cosmic", "Royal", "Sparkly", "Tiny", "Giant",
            "Funky", "Cheeky", "Gentle", "Mysterious", "Majestic", "Wild", "Daring", "Glorious", "Legendary",
            "Sleepy", "Elegant", "Excellent", "Fantastic", "Marvellous", "Super", "Ultra", "Mega", "Hyper", "Turbo",
            "Atomic", "Bubbly", "Cuddly", "Dazzling", "Dramatic", "Eager", "Epic", "Fierce", "Friendly", "Giddy",
            "Gleeful", "Groovy", "Heroic", "Humble", "Jazzy", "Jumpy", "Keen", "Kind", "Loud", "Lovely", "Magical",
            "Mellow", "Merry", "Mischievous", "Nifty", "Noble", "Peppy", "Perky", "Playful", "Plucky", "Polite",
            "Proud", "Quick", "Quirky", "Radiant", "Rowdy", "Sassy", "Shiny", "Shy", "Sly", "Smooth", "Snazzy",
            "Spiffy", "Spunky", "Stylish", "Swift", "Terrific", "Thrilling", "Tricky", "Trusty", "Vivid", "Wacky",
            "Witty", "Zany", "Zesty", "Dapper", "Dashing", "Feisty", "Frantic", "Gallant", "Hasty", "Hungry", "Itchy",
            "Jittery", "Lanky", "Lumpy", "Nervous", "Nimble", "Peckish", "Puffy", "Rapid", "Rusty", "Saucy",
            "Scrappy", "Slippery", "Sporty", "Sturdy", "Sunny", "Tough", "Wiggly", "Wonky", "Zippy", "Never",
            "Totally", "Mostly", "Barely", "Usually", "Rarely", "Simply", "Truly", "Really", "Ultimate", "Supreme",
            "Official", "Undefeated", "Unstoppable", "Invincible", "Lonely", "Brilliant", "Curious", "Cunning",
            "Smug",
        };
        private static readonly string[] A2 =
        {
            "Green", "Stomping", "Evil", "Diamond", "Little", "Fizzing", "Googly", "Sparkling", "Winning", "Boss",
            "Pink", "Golden", "Jumping", "Diving", "Wobbling", "Tumbling", "Purple", "Rainbow", "Bubbly", "Crispy",
            "Jelly", "Spicy", "Frosty", "Toasty", "Squishy", "Glittery", "Flying", "Rolling", "Grabbing", "Falling",
            "Neon", "Velvet", "Bouncing", "Sugary", "Wiggly", "Orange", "Thunder", "Fuzzy", "Stretchy", "Blue", "Red",
            "Yellow", "Silver", "Bronze", "Crimson", "Emerald", "Ruby", "Sapphire", "Turquoise", "Teal", "Lime",
            "Lemon", "Cherry", "Mint", "Peach", "Plum", "Coral", "Cosmic", "Galactic", "Lunar", "Solar", "Stellar",
            "Starry", "Sunny", "Cloudy", "Stormy", "Windy", "Snowy", "Icy", "Fiery", "Smoky", "Misty", "Dancing",
            "Singing", "Racing", "Running", "Sprinting", "Skipping", "Hopping", "Leaping", "Spinning", "Twirling",
            "Wiggling", "Giggling", "Cackling", "Snoring", "Sneezing", "Hiccuping", "Burping", "Munching",
            "Crunching", "Slurping", "Splashing", "Sliding", "Slipping", "Flipping", "Flopping", "Bonking", "Booping",
            "Squeaking", "Honking", "Roaring", "Purring", "Chirping", "Buzzing", "Glowing", "Shimmering", "Twinkling",
            "Fluffy", "Furry", "Spotty", "Stripy", "Checkered", "Polka", "Plaid", "Chunky", "Chubby", "Mini", "Maxi",
            "Jumbo", "Pocket", "Space", "Cyber", "Pixel", "Disco", "Retro", "Funky", "Groovy", "Candy", "Cookie",
            "Cupcake", "Donut", "Waffle", "Pancake", "Toffee", "Caramel", "Marshmallow", "Bubblegum", "Lollipop",
            "Gummy", "Sherbet",
        };
        private static readonly string[] N =
        {
            "Bean", "Queen", "Athlete", "Butler", "Hippo", "Bunny", "Baller", "Zoomer", "Turtle", "King", "Penguin",
            "Champion", "Noodle", "Dragon", "Unicorn", "Pickle", "Dancer", "Jellybean", "Hero", "Wizard", "Ninja",
            "Pirate", "Knight", "Gremlin", "Duck", "Panda", "Racer", "Sprinter", "Jumper", "Wobbler", "Diver",
            "Chicken", "Banana", "Muffin", "Potato", "Robot", "Legend", "Superstar", "Hamster", "Walrus", "Otter",
            "Badger", "Beaver", "Koala", "Llama", "Alpaca", "Giraffe", "Zebra", "Rhino", "Elephant", "Monkey",
            "Gorilla", "Lemur", "Sloth", "Raccoon", "Squirrel", "Hedgehog", "Ferret", "Weasel", "Mole", "Frog",
            "Toad", "Newt", "Gecko", "Iguana", "Chameleon", "Crocodile", "Shark", "Whale", "Dolphin", "Octopus",
            "Squid", "Crab", "Lobster", "Shrimp", "Jellyfish", "Starfish", "Seahorse", "Puffin", "Pelican",
            "Flamingo", "Parrot", "Toucan", "Owl", "Eagle", "Falcon", "Goose", "Swan", "Pigeon", "Rooster", "Turkey",
            "Ostrich", "Emu", "Kangaroo", "Wombat", "Platypus", "Moose", "Reindeer", "Bison", "Yak", "Goat", "Sheep",
            "Pig", "Cow", "Pony", "Donkey", "Mule", "Kitten", "Puppy", "Doggo", "Cat", "Tiger", "Lion", "Cheetah",
            "Leopard", "Jaguar", "Wolf", "Fox", "Bear", "Yeti", "Ghost", "Goblin", "Troll", "Ogre", "Elf", "Fairy",
            "Pixie", "Sprite", "Genie", "Mermaid", "Viking", "Samurai", "Cowboy", "Astronaut", "Chef", "Baker",
            "Plumber", "Detective", "Scientist", "Professor", "Captain", "Admiral", "General", "Sergeant", "Mayor",
            "Duke", "Duchess", "Prince", "Princess", "Emperor", "Jester", "Clown", "Mime", "Juggler", "Acrobat",
            "Gymnast", "Wrestler", "Boxer", "Goalie", "Striker", "Quarterback", "Referee", "Mascot", "Cheerleader",
            "Drummer", "Rockstar", "Popstar", "DJ", "Rapper", "Singer", "Poet", "Painter", "Sculptor", "Inventor",
            "Explorer", "Adventurer", "Wanderer", "Nomad", "Traveller", "Tourist", "Sailor", "Pilot", "Driver",
            "Skater", "Surfer", "Climber", "Runner", "Hopper", "Tumbler", "Bouncer", "Flopper", "Slider", "Grabber",
            "Dodger", "Winner", "Loser", "Rookie", "Veteran", "Master", "Apprentice", "Sidekick", "Villain", "Menace",
            "Rascal", "Scamp", "Goober", "Doofus", "Nugget", "Dumpling", "Biscuit", "Crumpet", "Pudding", "Tater",
            "Waffle", "Burrito", "Taco", "Nacho", "Pretzel", "Bagel", "Croissant", "Sausage", "Meatball", "Sprout",
            "Carrot", "Turnip", "Radish", "Pumpkin", "Melon", "Mango", "Kiwi",
        };
        private static readonly string[] First =
        {
            "jake", "emma", "liam", "noah", "olivia", "lucas", "mia", "ethan", "chloe", "leo", "max", "sophie",
            "ryan", "zoe", "tom", "lily", "kevin", "nina", "alex", "sam", "jordan", "marco", "luca", "hugo", "julia",
            "kai", "finn", "ella", "dylan", "maya", "theo", "lena", "adam", "sara", "nathan", "ava", "oscar", "ruby",
            "mateo", "lea", "enzo", "jade", "felix", "noa", "louis", "ines", "milo", "clara", "omar", "yuki", "aaron",
            "abby", "aiden", "alice", "amir", "amy", "andre", "anna", "anton", "aria", "arthur", "ash", "ayla", "ben",
            "bella", "blake", "bruno", "caleb", "camila", "carl", "carla", "cole", "connor", "dani", "daniel",
            "dario", "david", "diego", "eli", "elias", "elif", "emil", "eric", "erik", "eva", "ezra", "faith",
            "fatima", "fred", "gabe", "gaby", "george", "gianni", "grace", "hana", "hannah", "harry", "hassan",
            "ibrahim", "ida", "igor", "isaac", "isla", "ivan", "jack", "jasper", "jay", "jenna", "jesse", "jim",
            "joel", "jonas", "jose", "josh", "juan", "jules", "kaan", "karim", "kate", "katie", "kim", "kyle", "lara",
            "laura", "leon", "liv", "logan", "louie", "lucy", "luis", "luna", "malik", "marie", "mario", "mark",
            "mason", "matt", "maxime", "mehdi", "mila", "mo", "nadia", "nico", "nils", "noor", "ole", "oli", "owen",
            "paolo", "paul", "pedro", "pia", "quinn", "rafa", "rami", "ray", "remi", "rosa", "sacha", "sami", "santi",
            "sean", "seb", "sienna", "simon", "sofia", "stan", "tara", "tess", "tim", "timo", "toby", "troy", "tyler",
            "umar", "vic", "vince", "wes", "will", "xavi", "yara", "yasmin", "yusuf", "zack", "zara", "zayn", "ziggy",
        };
        private static readonly string[] Word =
        {
            "shadow", "pixel", "bean", "noob", "pro", "ninja", "ghost", "storm", "blaze", "frost", "toxic", "lazy",
            "crazy", "salty", "sweaty", "chill", "dark", "cookie", "potato", "panda", "tiger", "wolf", "fox",
            "dragon", "sniper", "turbo", "nova", "astro", "lunar", "cyber", "mango", "peach", "taco", "waffle",
            "nugget", "jelly", "slime", "crown", "wobble", "tumble", "goblin", "vibe", "ender", "creeper", "kirby",
            "yeet", "boba", "comet", "void", "venom", "viper", "raven", "phantom", "reaper", "rogue", "blitz", "bolt",
            "spark", "flash", "rocket", "jet", "laser", "neon", "glitch", "byte", "cache", "lag", "ping", "frame",
            "clutch", "tryhard", "bot", "meme", "sauce", "drip", "fire", "ice", "snow", "rain", "thunder", "cloud",
            "sky", "star", "moon", "sun", "planet", "galaxy", "orbit", "meteor", "cosmo", "zen", "mochi", "sushi",
            "ramen", "kebab", "fries", "pizza", "burger", "donut", "pancake", "bagel", "toast", "cheese", "pickle",
            "melon", "cherry", "berry", "lemon", "lime", "apple", "kiwi", "coco", "cocoa", "honey", "sugar", "candy",
            "gummy", "marsh", "bubble", "fizz", "soda", "pop", "rock", "jazz", "disco", "funky", "groovy", "retro",
            "arcade", "console", "joystick", "button", "combo", "quest", "loot", "raid", "boss", "level", "xp",
            "grind", "speedrun", "crash", "chaos", "havoc", "mayhem", "rage", "tilt", "hype", "goat", "legend",
            "mythic", "epic", "rare", "shiny", "golden", "silver", "crystal", "ruby", "jade", "onyx", "obsidian",
            "ember", "ash", "smoke", "mist", "fog", "dusk", "dawn", "night", "owl", "bat", "cat", "dog", "duck",
            "frog", "toad", "snail", "slug", "worm", "bug", "bee", "wasp", "moth", "fly", "ant", "hamster", "bunny",
            "otter", "beaver", "sloth", "koala", "lemur", "yak", "llama", "noodle", "dumpling", "tofu", "kimchi",
            "spud", "tater", "sprout", "radish", "turnip",
        };
        private static readonly string[] Word2 =
        {
            "master", "king", "queen", "lord", "gamer", "boy", "girl", "god", "lover", "hunter", "slayer", "player",
            "fan", "main", "boi", "beast", "x", "yt", "ttv", "plays", "gaming", "official", "dude", "kid", "man",
            "lady", "bro", "sis", "gang", "squad", "clan", "crew", "army", "fc", "tv", "live", "irl", "hd", "pro",
            "ace", "star", "lord88", "heart", "soul", "mind", "eyes", "hands", "feet", "face", "bean", "guy", "gal",
            "person", "warrior", "knight", "rider", "runner", "jumper", "diver", "grabber", "faller",
        };
        private static readonly string[] Handmade =
        {
            "BeanMachine", "Slimeclimber420", "crownhunter", "GrabGrabGrab", "dontpushme", "pls_dont_grab",
            "wobblewobble", "FallGuyFan2020", "tumbletown", "JellyJam", "DiveBomb99", "Hexagone_Hero", "DoorDashDiva",
            "SeeSawSally", "TipToeTony", "FruitChuteFred", "HoopsieDaisy", "RollOutRoland", "SlimeTime",
            "BlockPartyBoy", "PerfectMatcher", "EggThief", "TailSnatcher", "RoyalFumbler", "JinxMaster",
            "GateCrasher", "WhirlyGirl", "DizzyHeights", "FallMountainGoat", "CrownOrBust", "QualifiedSomehow",
            "EliminatedAgain", "FirstOut", "LastOneIn", "ThatOneBean", "yellowteambad", "blueteambest", "NotTheSlime",
            "ImGonnaGrabYou", "SorryForGrabbing", "GrabberOfTails", "EggCollector", "BallChaser", "CrownSnatcher",
            "HugMePls", "BeanThereDoneThat", "NoodleArms", "JellyLegs", "WobblyKnees", "FloppyBean", "SnackAttack",
            "MrBeanBag", "MrsWobbles", "SirTumblesALot", "LadyBouncesALot", "CaptainFlop", "GeneralGrab",
            "ProfessorDive", "DrSlime", "TheRealBean", "NotABot", "DefinitelyHuman", "TotallyNotABot", "JustABean",
            "AverageBeanEnjoyer", "BeanEnjoyer", "CertifiedBean", "BeanOfTheYear", "BeanDream", "GoldenCrown",
            "CrownJewel", "CrownCollector", "ShowWinner", "OneMoreShow", "LastShowIPromise", "ShowStopper",
            "RoundOneOut", "RoundFiveHero", "HexaGoneGuy", "HexaHater", "SlimeHater", "DoorDasher", "LuckyDoor",
            "WrongDoorAgain", "FakeDoorFinder", "BigYeetus", "SmallYeetus", "YeetCity", "Bouncer3000", "Tumbler2000",
            "Wobbler1999", "Jumpman", "Divekid", "Grabkid", "Bean_Lord", "Bean_Queen", "SaltyBean", "SpicyBean",
            "SweatyBean", "ChillBean", "ToxicBean", "CozyBean", "SleepyBean", "HungryBean", "AngryBean", "SadBean",
            "HappyBean", "ZoomBean", "BoomBean", "DoomBean", "GloomBean", "pinkbeanpower", "purplebeanpride",
            "orangeteamwins", "greenmachine", "redalert", "bluesky_bean", "yellowbelly", "whitepicketfence",
            "blackmamba_fg", "silverstreak", "goldrush", "copperpot", "ironbean", "steelnerves", "woodenspoon",
            "glasscannon", "paperbag", "rubberduck", "plasticfork", "metalhead", "stonecold", "sandcastle", "mudpie",
            "snowflake", "icecube", "firecracker", "thunderbolt", "lightningbug", "rainbowdash", "cloud9", "skyhigh",
            "moonwalker", "sunflower", "starboy", "galaxybrain", "spaceman", "rocketman", "astronut", "cometchaser",
            "meteorite", "blackhole", "bigbrainplays", "smallbrainplays", "nobrainjustbean", "onebraincell",
            "twobraincells", "thinkingbean", "overthinker", "underdog", "topdog", "hotdog", "corndog", "bulldog",
            "sheepdog", "watchdog", "doggo_fg", "catto_fg", "birb_fg", "froggo_fg", "duckyduck", "goosegoose",
            "chickennugget", "eggo", "pancakeman", "wafflehouse", "toastmaster", "breadwinner", "butterfingers",
            "jellyfingers", "sticky_fingers", "greasylightning", "noodleboi", "ramenlover", "sushiroll",
            "tacotuesday", "burritobean", "nachoaverage", "pizzaparty", "cheesepuff", "pretzelcrown", "bagelbites",
            "donutdive", "cupcakequeen", "cookiemonster", "brownieboss", "muffintop", "croissantking", "baguettebean",
            "crepequeen", "macaronmama", "gelatoguy", "sorbetsis", "milkshake", "smoothieking", "latteartist",
            "espressodepresso", "mochaloca", "chaitea", "bobabean", "matchamain", "pixelbean8bit", "retrogamer",
            "arcadeking", "consolecowboy", "pcmasterbean", "controllerbreaker", "ragequitter", "clutchking",
            "tiltedbean", "lagspike", "pingpong", "fpsdrop", "highping", "lowping", "zeroping", "netcodevictim",
            "desyncdaddy", "rubberbandman", "teleporter", "spawnkiller", "speedrunner", "any_percent", "glitchhunter",
            "bugfinder", "patchnotes", "updatepls", "seasonone", "season1vibes", "ogbean", "oldschoolbean",
            "nostalgiabean", "summer2020", "july2020", "lockdownbean", "quarantinebean", "stayhomebean",
            "washyourbeans", "maskedbean", "sixfeetaway",
        };
    }
}
